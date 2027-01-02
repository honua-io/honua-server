// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class AttachmentEndpoints
{
    private static async Task<IFormCollection?> TryReadAttachmentFormAsync(HttpContext context)
    {
        if (context.Request.HasFormContentType)
        {
            try
            {
                return await context.Request.ReadFormAsync(context.RequestAborted);
            }
            catch (Exception ex) when (MultipartBodyFailure.IsMalformedBody(ex))
            {
                var message = MultipartBodyFailure.MessageFor(ex);
                var error = MultipartBodyFailure.IsOversized(ex)
                    ? StandardErrorHelpers.CreatePayloadTooLarge(context, message)
                    : StandardErrorHelpers.CreateBadRequest(context, message);
                await error.ExecuteAsync(context);
                return null;
            }
        }

        var receivedContentType = string.IsNullOrWhiteSpace(context.Request.ContentType)
            ? "(missing)"
            : context.Request.ContentType.Split(';', 2)[0].Trim();

        await ValidationErrorHelpers.CreateUnsupportedMediaType(
            context,
            receivedContentType,
            SupportedAttachmentContentTypes).ExecuteAsync(context);
        return null;
    }

    internal readonly record struct AttachmentAccessContext(
        MetadataV2Service Service,
        MetadataV2Object Resource,
        int StorageLayerId,
        IFeatureReader Reader,
        MetadataV2Layer Publication);

    [RequiresPublishedLayerScope]
    private static async Task<bool> AuthorizeAttachmentOwnerEditAsync(
        HttpContext context,
        IFeatureReader featureReader,
        MetadataV2Object resource,
        int layerId,
        long featureId,
        AttributeRuleEditEvent editEvent,
        Feature? existingFeature = null)
    {
        var feature = existingFeature ?? await featureReader.GetAsync(layerId, featureId, context.RequestAborted)
            .ConfigureAwait(false);

        if (feature is not { } existing)
        {
            await StandardErrorHelpers.CreateNotFound(
                    context,
                    $"Feature {featureId} not found")
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return false;
        }

        if (resource.OwnerEditPolicy is not { Enabled: true } ownerPolicy)
        {
            return true;
        }

        var principal = context.User?.Identity?.IsAuthenticated == true
            ? new EditPrincipal(
                ServiceDataEditorAuthorization.ResolveOwnerSubject(context.User),
                IsAuthenticated: true,
                IsAdmin: ServiceDataEditorAuthorization.IsAdminPrincipal(context))
            : EditPrincipal.Anonymous;
        // The feature above is the masked read used for existence. The owner check uses a
        // separate policy query and does not copy that value onto the feature.
        var decision = await OwnerEditPolicyFieldAccess.AuthorizeAsync(
            featureReader,
            layerId,
            existing.Id,
            ownerPolicy,
            editEvent,
            principal,
            context.RequestAborted).ConfigureAwait(false);
        if (decision.IsAllowed)
        {
            return true;
        }

        await StandardErrorHelpers.CreateForbidden(
                context,
                decision.Reason ?? "Edit not permitted.")
            .ExecuteAsync(context)
            .ConfigureAwait(false);
        return false;
    }

    internal static string? DescribeDeniedAttachmentAccess(
        MetadataV2Service service,
        MetadataV2Layer? publication,
        MetadataV2Object resource,
        AccessScope scope,
        AuthorizationOperation? writeOperation)
    {
        if (!FeatureServerEndpoints.ResourceSupportsAttachmentsV2(resource))
        {
            return "Attachments are not supported for this layer.";
        }

        if (scope != AccessScope.Write)
        {
            return null;
        }

        var operation = writeOperation switch
        {
            AuthorizationOperation.Insert => "Create",
            AuthorizationOperation.Update => "Update",
            AuthorizationOperation.Delete => "Delete",
            _ => null
        };
        if (operation is not null &&
            !FeatureServerEndpoints.ServiceSupportsOperationV2(service, operation, publication))
        {
            return $"{operation} edits are not enabled for this service";
        }

        return null;
    }

    private readonly record struct AttachmentLayerAccessRequest(
        AccessScope Scope = AccessScope.Read,
        AuthorizationOperation? WriteOperation = null,
        string RequiredProtocol = "FeatureServer");

    private static Task<AttachmentAccessContext?> TryValidateLayerAccessAsync(
        HttpContext context,
        AccessScope scope = AccessScope.Read,
        AuthorizationOperation? writeOperation = null)
        => TryValidateLayerAccessAsync(context, new AttachmentLayerAccessRequest(scope, writeOperation));

    private static async Task<AttachmentAccessContext?> TryValidateLayerAccessAsync(
        HttpContext context,
        AttachmentLayerAccessRequest access)
    {
        var scope = access.Scope;
        var writeOperation = access.WriteOperation;
        var routeValidator = context.RequestServices.GetRequiredService<IRouteParameterValidator>();
        var serviceResult = routeValidator.ValidateServiceId(context);
        if (!serviceResult.IsValid || string.IsNullOrWhiteSpace(serviceResult.Value))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(
                context,
                serviceResult.ErrorMessage ?? "Service ID is required");
            return null;
        }

        var layerResult = routeValidator.ValidateLayerId(context);
        if (!layerResult.IsValid)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(
                context,
                layerResult.ErrorMessage ?? "Layer ID must be a valid integer");
            return null;
        }

        var serviceId = serviceResult.Value!;
        var layerId = layerResult.Value;

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger,
            access.RequiredProtocol,
            context.RequestAborted);
        if (!validationResult.IsValid)
        {
            await validationResult.ErrorResult!.ExecuteAsync(context);
            return null;
        }

        var service = validationResult.Service!;
        var publication = validationResult.Publication!;
        var resource = validationResult.Resource!;

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            resource,
            AccessPolicyHelpers.DefaultOperationForScope(scope),
            service,
            context.RequestAborted).ConfigureAwait(false);
        if (accessError != null)
        {
            await accessError.ExecuteAsync(context);
            return null;
        }

        if (scope == AccessScope.Write)
        {
            // Per-operation authorization (BH3-001/BH3-014): an attachment add/update/delete
            // authorizes as Insert/Update/Delete respectively, so a grant for one attachment
            // mutation cannot authorize another. Absent a specific operation (defensive default),
            // the coarse any-write gate is used.
            var rbacError = writeOperation is { } op
                ? await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                    context,
                    resource,
                    service,
                    op,
                    context.RequestAborted)
                : await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                    context,
                    resource,
                    service,
                    context.RequestAborted);
            if (rbacError != null)
            {
                await rbacError.ExecuteAsync(context);
                return null;
            }
        }

        // After RBAC, so an unauthenticated caller still receives 401/403. Declared edit
        // capabilities use the same resolver as applyEdits: silence is Query-only.
        var attachmentDenial = DescribeDeniedAttachmentAccess(service, publication, resource, scope, writeOperation);
        if (attachmentDenial is not null)
        {
            await StandardErrorHelpers.CreateBadRequest(context, attachmentDenial)
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return null;
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(publication);
        if (storageLayerId is null)
        {
            await StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.").ExecuteAsync(context);
            return null;
        }

        var reader = string.IsNullOrEmpty(publication.StorageBindingId)
            ? context.RequestServices.GetRequiredService<IFeatureReader>()
            : await context.RequestServices.GetRequiredService<FeatureProviderQueryRouter>()
                .ResolveReaderAsync(snapshot, service, resource, publication, storageLayerId.Value,
                    FeatureProviderReadOperation.Query, context.RequestAborted).ConfigureAwait(false);

        return new AttachmentAccessContext(service, resource, storageLayerId.Value, reader, publication);
    }
}
