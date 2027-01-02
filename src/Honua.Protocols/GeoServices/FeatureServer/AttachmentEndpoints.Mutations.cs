// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class AttachmentEndpoints
{
    private static async Task HandleAddAttachment(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context, AccessScope.Write, AuthorizationOperation.Insert);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;
        var form = await TryReadAttachmentFormAsync(context);
        // A missing form fails closed after TryValidateLayerAccessAsync has already authorized layer access.
        if (form == null) // codeql[cs/user-controlled-bypass]: TryValidateLayerAccessAsync already ran; missing form fails closed.
        {
            return;
        }

        var objectIdValue = context.Request.Query.TryGetValue("objectId", out var queryObjectId)
            ? queryObjectId.ToString()
            : null;

        if (string.IsNullOrWhiteSpace(objectIdValue) &&
            form.TryGetValue("objectId", out var formObjectId))
        {
            objectIdValue = formObjectId.ToString();
        }

        var routeFeatureId = TryGetRouteLongValue(context, "featureId", out var routeFeatureIdError);
        if (routeFeatureIdError != null)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, routeFeatureIdError);
            return;
        }

        long featureId;
        if (routeFeatureId.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(objectIdValue) &&
                long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectIdFromBody) &&
                objectIdFromBody != routeFeatureId.Value)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId does not match featureId route parameter");
                return;
            }

            featureId = routeFeatureId.Value;
        }
        else if (!long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId parameter is required");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            layerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        if (form.Files.Count == 0)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "At least one file must be uploaded");
            return;
        }

        var file = form.Files[0];
        var keywords = form.TryGetValue("keywords", out var keywordsValue) ? keywordsValue.ToString() : null;

        if (!await AuthorizeAttachmentOwnerEditAsync(
                context,
                resource.Value.Reader,
                resource.Value.Resource,
                layerId,
                featureId,
                AttributeRuleEditEvent.Update,
                feature).ConfigureAwait(false))
        {
            return;
        }

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>();
        var securityOptions = context.RequestServices.GetRequiredService<IOptions<FileUploadSecurityOptions>>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await ExecuteAddAttachmentAsync(
            new AddAttachmentCall
            {
                Context = context,
                LayerId = layerId,
                FeatureId = featureId,
                File = file,
                Keywords = keywords,
                AttachmentStore = attachmentStore,
                Limits = limitsOptions.Value.Attachments,
                SecurityOptions = securityOptions.Value,
                Logger = logger,
                StorageFeatureId = feature.Value.Id,
            },
            context.RequestAborted).ConfigureAwait(false);

        if (result is not null)
        {
            await result.ExecuteAsync(context);
        }
    }

    private static async Task HandleUpdateAttachment(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context, AccessScope.Write, AuthorizationOperation.Update);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;
        var form = await TryReadAttachmentFormAsync(context);
        // A missing form fails closed after TryValidateLayerAccessAsync has already authorized layer access.
        if (form == null) // codeql[cs/user-controlled-bypass]: TryValidateLayerAccessAsync already ran; missing form fails closed.
        {
            return;
        }

        var routeFeatureId = TryGetRouteLongValue(context, "featureId", out var routeFeatureIdError);
        if (routeFeatureIdError != null)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, routeFeatureIdError);
            return;
        }

        var objectIdValue = form.TryGetValue("objectId", out var formObjectId)
            ? formObjectId.ToString()
            : context.Request.Query.TryGetValue("objectId", out var queryObjectId)
                ? queryObjectId.ToString()
                : null;

        long featureId;
        if (routeFeatureId.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(objectIdValue) &&
                long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectIdFromBody) &&
                objectIdFromBody != routeFeatureId.Value)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId does not match featureId route parameter");
                return;
            }

            featureId = routeFeatureId.Value;
        }
        else if (!long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId parameter is required");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            layerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        if (!await AuthorizeAttachmentOwnerEditAsync(
                context,
                resource.Value.Reader,
                resource.Value.Resource,
                layerId,
                featureId,
                AttributeRuleEditEvent.Update,
                feature).ConfigureAwait(false))
        {
            return;
        }

        var attachmentIdRaw = form.TryGetValue("attachmentId", out var attachmentIdValue)
            ? attachmentIdValue.ToString()
            : context.Request.Query.TryGetValue("attachmentId", out var queryAttachmentId)
                ? queryAttachmentId.ToString()
                : null;

        if (!long.TryParse(attachmentIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var attachmentId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "attachmentId parameter is required");
            return;
        }

        var keywords = form.TryGetValue("keywords", out var keywordsValue)
            ? AttachmentKeywordChange.Set(keywordsValue.ToString())
            : AttachmentKeywordChange.Preserve;
        var file = form.Files.Count > 0 ? form.Files[0] : null;

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>();
        var securityOptions = context.RequestServices.GetRequiredService<IOptions<FileUploadSecurityOptions>>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.UpdateAttachmentAsync(
            new UpdateAttachmentCall
            {
                Context = context,
                LayerId = layerId,
                FeatureId = featureId,
                AttachmentId = attachmentId,
                File = file,
                Keywords = keywords,
                AttachmentStore = attachmentStore,
                Limits = limitsOptions.Value.Attachments,
                SecurityOptions = securityOptions.Value,
                Logger = logger,
                StorageFeatureId = feature.Value.Id,
            },
            context.RequestAborted);

        await result.ExecuteAsync(context);
    }

    private static async Task HandleDeleteAttachments(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context, AccessScope.Write, AuthorizationOperation.Delete);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;
        var routeFeatureId = TryGetRouteLongValue(context, "featureId", out var routeFeatureIdError);
        if (routeFeatureIdError != null)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, routeFeatureIdError);
            return;
        }

        var form = await TryReadAttachmentFormAsync(context);
        // A missing form fails closed after TryValidateLayerAccessAsync has already authorized layer access.
        if (form == null) // codeql[cs/user-controlled-bypass]: TryValidateLayerAccessAsync already ran; missing form fails closed.
        {
            return;
        }

        var objectIdValue = form.TryGetValue("objectId", out var formObjectId)
            ? formObjectId.ToString()
            : context.Request.Query.TryGetValue("objectId", out var queryObjectId)
                ? queryObjectId.ToString()
                : null;

        long featureId;
        if (routeFeatureId.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(objectIdValue) &&
                long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectIdFromBody) &&
                objectIdFromBody != routeFeatureId.Value)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId does not match featureId route parameter");
                return;
            }

            featureId = routeFeatureId.Value;
        }
        else if (!long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId parameter is required");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            layerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        if (!await AuthorizeAttachmentOwnerEditAsync(
                context,
                resource.Value.Reader,
                resource.Value.Resource,
                layerId,
                featureId,
                AttributeRuleEditEvent.Delete,
                feature).ConfigureAwait(false))
        {
            return;
        }

        var attachmentIdsValue = form.TryGetValue("attachmentIds", out var formAttachmentIds)
            ? formAttachmentIds.ToString()
            : context.Request.Query.TryGetValue("attachmentIds", out var queryAttachmentIds)
                ? queryAttachmentIds.ToString()
                : null;

        if (string.IsNullOrWhiteSpace(attachmentIdsValue))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "attachmentIds parameter is required");
            return;
        }

        // Parse comma-separated attachment IDs
        var attachmentIdStrings = attachmentIdsValue.Split(',', StringSplitOptions.TrimEntries);
        var attachmentIds = new List<long>();

        foreach (var idString in attachmentIdStrings)
        {
            if (idString.Length == 0 ||
                !long.TryParse(idString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "attachmentIds parameter must contain only numeric values");
                return;
            }

            attachmentIds.Add(id);
        }

        if (attachmentIds.Count == 0)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "At least one valid attachment ID is required");
            return;
        }

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.DeleteAttachmentsAsync(
            context,
            layerId,
            featureId,
            attachmentIds.ToArray(),
            attachmentStore,
            logger,
            context.RequestAborted,
            feature.Value.Id);

        await result.ExecuteAsync(context);
    }
}
