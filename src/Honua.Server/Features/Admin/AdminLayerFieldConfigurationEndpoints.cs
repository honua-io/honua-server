// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class AdminLayerFieldConfigurationEndpoints
{
    private const int MaxFieldAliasLength = 256;

    public static void MapAdminLayerFieldConfigurationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/metadata/layers")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Metadata", "Fields")
            .RequireAdminAuthorization();

        var getFields = AdminHttpOperationRouteBinding.ForApi("admin.layer.fields.get", "/metadata/layers", "/{storageLayerId:int}/fields");
        _ = group.MapMethods(getFields.RoutePattern, getFields.Methods, HandleGetLayerFields)
            .WithAdminOperation(getFields.Definition)
            .WithSummary("Get persisted layer field configuration");

        var setFields = AdminHttpOperationRouteBinding.ForApi("admin.layer.fields.set", "/metadata/layers", "/{storageLayerId:int}/fields");
        _ = group.MapMethods(setFields.RoutePattern, setFields.Methods, HandleUpdateLayerFields)
            .WithAdminOperation(setFields.Definition)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithSummary("Update persisted layer field aliases, domains, and visibility");

        _ = group.MapPost("/{storageLayerId:int}/sync-schema", HandleSyncLayerSchema)
            .WithName("SyncAdminLayerSchema")
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState)
            .WithSummary("Bring a source-backed layer's fields back in line with its source table");
    }

    private static async Task<IResult> HandleGetLayerFields(int storageLayerId, HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var fieldConfigurationStore = context.RequestServices.GetRequiredService<ILayerFieldConfigurationStore>();
        var graphStore = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var layerResult = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync((storageLayerId, context), resourceValidator, cancellationToken).ConfigureAwait(false);
        if (layerResult.Problem != null || layerResult.Resource == null)
        {
            return layerResult.Problem!;
        }

        var configurations = await fieldConfigurationStore.GetFieldConfigurationsAsync(storageLayerId, cancellationToken)
            .ConfigureAwait(false);
        var current = AdminLayerConfigurationTargets.Resolve(
            await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false),
            storageLayerId);
        var response = BuildResponse(storageLayerId, current.Resource ?? layerResult.Resource, configurations);
        return Results.Json(
            ApiResponse<LayerFieldConfigurationResponse>.CreateSuccess(response),
            LayerFieldConfigurationJsonContext.Default.ApiResponseLayerFieldConfigurationResponse);
    }

    private static async Task<IResult> HandleUpdateLayerFields(
        int storageLayerId,
        LayerFieldConfigurationUpdateRequest request,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] ILayerFieldConfigurationStore fieldConfigurationStore,
        [FromServices] IMetadataV2GraphStore graphStore,
        [FromServices] OutputCacheInvalidationService cacheInvalidator,
        CancellationToken cancellationToken)
    {
        var layerResult = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync((storageLayerId, context), resourceValidator, cancellationToken).ConfigureAwait(false);
        if (layerResult.Problem != null || layerResult.Resource == null)
        {
            return layerResult.Problem!;
        }

        var preview = AdminLayerConfigurationTargets.Resolve(
            await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false),
            storageLayerId);
        if (preview.IsAmbiguous)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                preview.ConflictDetail ?? "The layer id is published by more than one resource.");
        }

        var storedConfigurations = await fieldConfigurationStore.GetFieldConfigurationsAsync(storageLayerId, cancellationToken)
            .ConfigureAwait(false);
        var resource = CarryLegacyConfigurations(preview.Resource ?? layerResult.Resource, storedConfigurations);
        var validationError = ValidateRequest(storageLayerId, resource, request);
        if (validationError != null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, validationError);
        }

        var layerFields = SchemaFieldsByName(resource);
        if (AuthorizeVisibilityChanges(context, layerFields, request.Fields) is { } visibilityDenial)
        {
            return visibilityDenial;
        }

        var updates = request.Fields
            .Select(field => ToFieldUpdate(field, layerFields[field.Name.Trim()]))
            .ToArray();

        var applied = await ApplyUpdatedFieldConfigurationsAsync(
                new FieldConfigurationStores(graphStore, fieldConfigurationStore),
                new FieldConfigurationSave(storageLayerId, updates),
                cancellationToken)
            .ConfigureAwait(false);
        if (applied.IsAmbiguous || applied.ConflictDetail is not null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                applied.ConflictDetail ?? "The layer id is published by more than one resource.");
        }

        await cacheInvalidator.InvalidateServiceCatalogAsync(null, [storageLayerId], cancellationToken).ConfigureAwait(false);

        var response = BuildResponse(storageLayerId, applied.SavedResource ?? resource, applied.Configurations);
        return Results.Json(
            ApiResponse<LayerFieldConfigurationResponse>.CreateSuccess(response),
            LayerFieldConfigurationJsonContext.Default.ApiResponseLayerFieldConfigurationResponse);
    }

    private static LayerFieldConfigurationUpdate ToFieldUpdate(
        LayerFieldConfigurationUpdateItem field,
        MetadataV2Field layerField)
        => new(
            layerField.Name,
            field.AliasSpecified ? NormalizeAlias(field.Alias) : null,
            field.DomainSpecified ? LayerFieldDomainRules.Normalize(layerField, field.Domain) : null,
            field.Hidden.HasValue && field.Hidden.Value != layerField.Hidden ? field.Hidden : null)
        {
            KeepsAlias = !field.AliasSpecified,
            KeepsDomain = !field.DomainSpecified,
        };

    private static IResult? AuthorizeVisibilityChanges(
        HttpContext context,
        Dictionary<string, MetadataV2Field> layerFields,
        IReadOnlyList<LayerFieldConfigurationUpdateItem> requestedFields)
    {
        var changesVisibility = requestedFields.Any(field =>
            field.Hidden.HasValue
            && field.Hidden.Value != layerFields[field.Name.Trim()].Hidden);
        if (!changesVisibility)
        {
            return null;
        }

        if (PlatformDeployAuthority.Deny(context) is { } platformDenial)
        {
            return platformDenial;
        }

        return AdminApiKeyPermission.HasCredentialManagementAuthority(context)
            ? null
            : ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status403Forbidden,
                CredentialManagementAuthorityFilter.Refusal);
    }

    private static Dictionary<string, MetadataV2Field> SchemaFieldsByName(MetadataV2Object resource)
        => resource.SchemaFields.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);

    private static string? ValidateRequest(
        int storageLayerId,
        MetadataV2Object resource,
        LayerFieldConfigurationUpdateRequest request)
    {
        if (request.Fields.Count == 0)
        {
            return "At least one field configuration update is required.";
        }

        var knownFields = SchemaFieldsByName(resource);
        var primaryIdFieldName = resource.FindPrimaryIdField()?.Name;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in request.Fields)
        {
            if (string.IsNullOrWhiteSpace(field.Name))
            {
                return "Field name is required.";
            }

            var fieldName = field.Name.Trim();
            if (!knownFields.TryGetValue(fieldName, out var layerField))
            {
                return $"Field '{fieldName}' does not exist on layer {storageLayerId}.";
            }

            if (!seen.Add(fieldName))
            {
                return $"Field '{fieldName}' is configured more than once.";
            }

            if (field.Alias?.Trim().Length > MaxFieldAliasLength)
            {
                return $"Alias for field '{fieldName}' must be {MaxFieldAliasLength} characters or fewer.";
            }

            if (field.Hidden == true && IsRequiredProtocolField(layerField, primaryIdFieldName))
            {
                return $"Field '{fieldName}' cannot be hidden because it is required by public protocol contracts.";
            }

            var domainError = LayerFieldDomainRules.Validate(layerField, field.Domain);
            if (domainError != null)
            {
                return domainError;
            }
        }

        return null;
    }

    private static bool IsRequiredProtocolField(MetadataV2Field field, string? primaryIdFieldName)
        => field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography
           || (primaryIdFieldName is not null
               && field.Name.Equals(primaryIdFieldName, StringComparison.OrdinalIgnoreCase))
           || field.Name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase);

    private static LayerFieldConfigurationResponse BuildResponse(
        int storageLayerId,
        MetadataV2Object resource,
        IReadOnlyList<LayerFieldConfiguration> configurations)
    {
        var fields = CarryLegacyConfigurations(resource, configurations).SchemaFields
            .Select(field => new LayerFieldConfigurationItem
            {
                Name = field.Name,
                Type = field.Type.ToString(),
                Alias = field.Alias,
                Domain = LayerFieldDomainRules.Report(field),
                Hidden = field.Hidden
            })
            .ToArray();

        return new LayerFieldConfigurationResponse
        {
            StorageLayerId = storageLayerId,
            Fields = fields
        };
    }

    // The graph is written before the field store so a graph failure does not leave alias, domain, and hidden rows committed.
    // Saves of one layer run one at a time: the settings carried from the field store must still be current when the graph
    // is written, so a concurrent reset either finishes first and is read, or starts after and wins.
    internal static async Task<AdminLayerFieldApplyResult> ApplyUpdatedFieldConfigurationsAsync(
        FieldConfigurationStores stores,
        FieldConfigurationSave save,
        CancellationToken cancellationToken)
    {
        var saveLock = await stores.FieldConfigurationStore.TryLockSaveAsync(save.StorageLayerId, cancellationToken).ConfigureAwait(false);
        if (saveLock is null)
        {
            return AdminLayerFieldApplyResult.Busy;
        }

        await using (saveLock.ConfigureAwait(false))
        {
            return await ApplyWhileLockedAsync(stores, save, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<AdminLayerFieldApplyResult> ApplyWhileLockedAsync(
        FieldConfigurationStores stores,
        FieldConfigurationSave save,
        CancellationToken cancellationToken)
    {
        var (graphStore, fieldConfigurationStore) = stores;
        var (storageLayerId, updates) = save;
        var preview = AdminLayerConfigurationTargets.Resolve(
            await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false),
            storageLayerId);
        if (preview.IsAmbiguous)
        {
            return AdminLayerFieldApplyResult.Ambiguous(preview.ConflictDetail!);
        }

        var legacyConfigurations = await fieldConfigurationStore.GetFieldConfigurationsAsync(storageLayerId, cancellationToken)
            .ConfigureAwait(false);
        MetadataV2Object? savedResource = null;
        var written = await AdminLayerConfigurationTargets.WriteAsync(
            graphStore,
            storageLayerId,
            resource => savedResource = ApplyFieldConfigurationUpdates(CarryLegacyConfigurations(resource, legacyConfigurations), updates),
            cancellationToken).ConfigureAwait(false);
        if (written.IsAmbiguous)
        {
            return AdminLayerFieldApplyResult.Ambiguous(written.ConflictDetail!);
        }

        var stored = await fieldConfigurationStore.UpdateFieldConfigurationsAsync(
                storageLayerId,
                savedResource is null ? updates : CompleteUpdates(savedResource, updates, legacyConfigurations),
                cancellationToken)
            .ConfigureAwait(false);
        return new AdminLayerFieldApplyResult(false, null, stored) { SavedResource = savedResource };
    }

    // The field store gets every setting of a saved field, so a setting it held that the graph never served
    // cannot stand in for the field after its last graph setting is cleared. A domain the save left alone and the store
    // never held stays out of it, so the store shows which domains were saved rather than published by the source.
    private static LayerFieldConfigurationUpdate[] CompleteUpdates(
        MetadataV2Object savedResource,
        IReadOnlyList<LayerFieldConfigurationUpdate> updates,
        IReadOnlyList<LayerFieldConfiguration> stored)
    {
        var savedFields = SchemaFieldsByName(savedResource);
        return updates
            .Select(update => savedFields.TryGetValue(update.Name, out var saved)
                ? new LayerFieldConfigurationUpdate(update.Name, saved.Alias, saved.Domain, saved.Hidden)
                {
                    KeepsDomain = update.KeepsDomain && stored.ForField(update.Name)?.Domain is null,
                }
                : update)
            .ToArray();
    }

    private static MetadataV2Object CarryLegacyConfigurations(
        MetadataV2Object resource,
        IReadOnlyList<LayerFieldConfiguration> legacyConfigurations)
        => resource with { SchemaFields = resource.SchemaFields.WithStoredSettings(legacyConfigurations) };

    private static MetadataV2Object ApplyFieldConfigurationUpdates(
        MetadataV2Object resource,
        IReadOnlyList<LayerFieldConfigurationUpdate> updates)
    {
        var updateMap = new Dictionary<string, LayerFieldConfigurationUpdate>(StringComparer.OrdinalIgnoreCase);
        foreach (var update in updates)
        {
            updateMap[update.Name] = update;
        }

        var fields = resource.SchemaFields
            .Select(field => updateMap.TryGetValue(field.Name, out var update)
                ? field with
                {
                    Alias = update.KeepsAlias ? field.Alias : update.Alias,
                    Domain = update.KeepsDomain ? field.Domain : update.Domain,
                    Hidden = update.Hidden ?? field.Hidden
                }
                : field)
            .ToArray();
        return resource with { SchemaFields = fields };
    }

    private static string? NormalizeAlias(string? alias)
    {
        var trimmed = alias?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

internal readonly record struct AdminLayerFieldApplyResult(
    bool IsAmbiguous,
    string? ConflictDetail,
    IReadOnlyList<LayerFieldConfiguration> Configurations)
{
    public MetadataV2Object? SavedResource { get; init; }

    public static AdminLayerFieldApplyResult Busy { get; } = new(
        false,
        "Another field-configuration save for this layer is in progress. Reload and try again.",
        Array.Empty<LayerFieldConfiguration>());

    public static AdminLayerFieldApplyResult Ambiguous(string detail)
        => new(true, detail, Array.Empty<LayerFieldConfiguration>());
}

internal sealed record FieldConfigurationStores(
    IMetadataV2GraphStore GraphStore,
    ILayerFieldConfigurationStore FieldConfigurationStore);

internal sealed record FieldConfigurationSave(int StorageLayerId, IReadOnlyList<LayerFieldConfigurationUpdate> Updates);
