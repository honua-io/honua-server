// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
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

internal static class AdminLayerFieldConfigurationEndpoints
{
    private const int MaxFieldAliasLength = 256;
    private const int MaxDomainNameLength = 128;
    private const int MaxDomainLabelLength = 256;
    private const int MaxCodedValues = 512;
    internal const string SchemaRemovedExtensionKey = "honua:schemaRemoved";
    private static readonly JsonElement TrueJsonElement = JsonElement.Parse("true");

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
            .WithSummary("Update persisted layer field aliases, coded-value domains, and visibility");

        _ = group.MapPost("/{storageLayerId:int}/sync-schema", HandleSyncLayerSchema)
            .WithName("SyncAdminLayerSchema")
            .WithSummary("Re-introspect backing PostGIS table columns and synchronize layer schema fields");
    }

    private static async Task<IResult> HandleGetLayerFields(
        int storageLayerId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] ILayerFieldConfigurationStore fieldConfigurationStore,
        CancellationToken cancellationToken)
    {
        var layerResult = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync((storageLayerId, context), resourceValidator, cancellationToken).ConfigureAwait(false);
        if (layerResult.Problem != null || layerResult.Resource == null)
        {
            return layerResult.Problem!;
        }

        var configurations = await fieldConfigurationStore.GetFieldConfigurationsAsync(storageLayerId, cancellationToken)
            .ConfigureAwait(false);
        var response = BuildResponse(storageLayerId, layerResult.Resource, configurations);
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

        var validationError = ValidateRequest(storageLayerId, layerResult.Resource, request);
        if (validationError != null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, validationError);
        }

        var updates = request.Fields
            .Select(field => new LayerFieldConfigurationUpdate(
                field.Name.Trim(),
                NormalizeAlias(field.Alias),
                field.Domain,
                field.Hidden))
            .ToArray();

        var applied = await ApplyUpdatedFieldConfigurationsAsync(
                graphStore,
                fieldConfigurationStore,
                storageLayerId,
                updates,
                cancellationToken)
            .ConfigureAwait(false);
        if (applied.IsAmbiguous)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                applied.ConflictDetail ?? "The layer id is published by more than one resource.");
        }

        var configurations = applied.Configurations;
        await cacheInvalidator.InvalidateServiceCatalogAsync(null, [storageLayerId], cancellationToken).ConfigureAwait(false);

        var response = BuildResponse(storageLayerId, layerResult.Resource, configurations);
        return Results.Json(
            ApiResponse<LayerFieldConfigurationResponse>.CreateSuccess(response),
            LayerFieldConfigurationJsonContext.Default.ApiResponseLayerFieldConfigurationResponse);
    }

    private static async Task<IResult> HandleSyncLayerSchema(
        int storageLayerId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] ILayerFieldConfigurationStore fieldConfigurationStore,
        [FromServices] IMetadataV2GraphStore graphStore,
        [FromServices] OutputCacheInvalidationService cacheInvalidator,
        CancellationToken cancellationToken)
    {
        var layerResult = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync(
                (storageLayerId, context), resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (layerResult.Problem != null || layerResult.Resource == null)
        {
            return layerResult.Problem!;
        }

        var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var preview = AdminLayerConfigurationTargets.Resolve(snapshot, storageLayerId);
        if (preview.IsAmbiguous)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                preview.ConflictDetail ?? "The layer id is published by more than one resource.");
        }

        var targetResource = preview.Resource ?? layerResult.Resource;
        var tableResolution = AdminLayerTableTargetResolver.ResolvePostgresTable(snapshot, targetResource, storageLayerId);
        if (tableResolution.Target is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                tableResolution.UnsupportedReason ?? "Layer is not backed by an introspectable PostGIS table.");
        }

        var introspection = context.RequestServices.GetService<ILayerTableIntrospectionService>();
        if (introspection is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status501NotImplemented,
                "PostGIS table introspection is not available in this host.");
        }

        IReadOnlyList<IntrospectedTableColumn>? tableColumns;
        try
        {
            tableColumns = await introspection.GetTableColumnsAsync(tableResolution.Target, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status503ServiceUnavailable,
                ex.Message);
        }

        if (tableColumns is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                $"Backing table '{tableResolution.Target.SchemaName}.{tableResolution.Target.TableName}' was not found in the database.");
        }

        var existingConfigurations = await fieldConfigurationStore.GetFieldConfigurationsAsync(storageLayerId, cancellationToken)
            .ConfigureAwait(false);

        SchemaSyncMergeResult? mergeResult = null;
        MetadataV2Object? mutatedResource = null;
        var written = await AdminLayerConfigurationTargets.WriteAsync(
                graphStore,
                storageLayerId,
                resource =>
                {
                    mergeResult = MergeSchemaFields(resource.SchemaFields, tableColumns, existingConfigurations);
                    mutatedResource = resource with { SchemaFields = mergeResult.Fields };
                    return mutatedResource;
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (written.IsAmbiguous)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                written.ConflictDetail ?? "The layer id is published by more than one resource.");
        }

        var effectiveMerge = mergeResult ?? MergeSchemaFields(targetResource.SchemaFields, tableColumns, existingConfigurations);
        var updatedResource = mutatedResource ?? (targetResource with { SchemaFields = effectiveMerge.Fields });

        var storeUpdates = BuildFieldStoreSyncUpdates(existingConfigurations, effectiveMerge);
        var persistedConfigurations = storeUpdates.Count > 0
            ? await fieldConfigurationStore.UpdateFieldConfigurationsAsync(storageLayerId, storeUpdates, cancellationToken)
                .ConfigureAwait(false)
            : existingConfigurations;

        await cacheInvalidator.InvalidateServiceCatalogAsync(null, [storageLayerId], cancellationToken).ConfigureAwait(false);

        var response = new LayerSyncSchemaResponse
        {
            StorageLayerId = storageLayerId,
            AddedFields = effectiveMerge.AddedFields,
            RemovedFields = effectiveMerge.RemovedFields,
            UpdatedFields = effectiveMerge.UpdatedFields,
            Fields = BuildFieldItems(updatedResource, persistedConfigurations),
        };
        return Results.Json(
            ApiResponse<LayerSyncSchemaResponse>.CreateSuccess(response),
            LayerFieldConfigurationJsonContext.Default.ApiResponseLayerSyncSchemaResponse);
    }

    private static string? ValidateRequest(
        int storageLayerId,
        MetadataV2Object resource,
        LayerFieldConfigurationUpdateRequest request)
    {
        if (request.Fields.Count == 0)
        {
            return "At least one field configuration update is required.";
        }

        var knownFields = resource.SchemaFields.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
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

            var domainError = ValidateDomain(fieldName, field.Domain);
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

    private static string? ValidateDomain(string fieldName, MetadataV2FieldDomain? domain)
    {
        if (domain == null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(domain.Name) || domain.Name.Length > MaxDomainNameLength)
        {
            return $"Domain name for field '{fieldName}' must be 1 to {MaxDomainNameLength} characters.";
        }

        if (!string.Equals(domain.Type, "codedValue", StringComparison.OrdinalIgnoreCase))
        {
            return $"Domain for field '{fieldName}' must use type 'codedValue'.";
        }

        if (domain.CodedValues.Count == 0)
        {
            return $"Domain for field '{fieldName}' must include at least one coded value.";
        }

        if (domain.CodedValues.Count > MaxCodedValues)
        {
            return $"Domain for field '{fieldName}' must include {MaxCodedValues} coded values or fewer.";
        }

        var seenCodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var codedValue in domain.CodedValues)
        {
            if (codedValue.Code.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return $"Domain code for field '{fieldName}' is required.";
            }

            if (string.IsNullOrWhiteSpace(codedValue.Name) || codedValue.Name.Length > MaxDomainLabelLength)
            {
                return $"Domain label for field '{fieldName}' must be 1 to {MaxDomainLabelLength} characters.";
            }

            if (!seenCodes.Add(codedValue.Code.GetRawText()))
            {
                return $"Domain code '{codedValue.Code.GetRawText()}' for field '{fieldName}' is duplicated.";
            }
        }

        return null;
    }

    private static LayerFieldConfigurationResponse BuildResponse(
        int storageLayerId,
        MetadataV2Object resource,
        IReadOnlyList<LayerFieldConfiguration> configurations)
    {
        return new LayerFieldConfigurationResponse
        {
            StorageLayerId = storageLayerId,
            Fields = BuildFieldItems(resource, configurations)
        };
    }

    private static LayerFieldConfigurationItem[] BuildFieldItems(
        MetadataV2Object resource,
        IReadOnlyList<LayerFieldConfiguration> configurations)
    {
        var configurationMap = configurations.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        // When no override row exists in layer_fields, fall back to the Metadata v2 field
        // values (Alias ?? Description, Domain, Hidden) so newly synced or removed fields
        // still report accurate configuration.
        return resource.SchemaFields
            .Select(field =>
            {
                configurationMap.TryGetValue(field.Name, out var configuration);
                var removed = IsFieldMarkedRemoved(field);
                return new LayerFieldConfigurationItem
                {
                    Name = field.Name,
                    Type = field.Type.ToString(),
                    Alias = configuration is null ? field.Alias ?? field.Description : configuration.Alias,
                    Domain = configuration is null ? field.Domain : configuration.Domain,
                    Hidden = (configuration is null ? field.Hidden : configuration.Hidden) || removed,
                    Removed = removed
                };
            })
            .ToArray();
    }

    internal static bool IsFieldMarkedRemoved(MetadataV2Field field)
        => field.Extensions.TryGetValue(SchemaRemovedExtensionKey, out var value)
           && value.ValueKind == JsonValueKind.True;

    internal static SchemaSyncMergeResult MergeSchemaFields(
        IReadOnlyList<MetadataV2Field> existingFields,
        IReadOnlyList<IntrospectedTableColumn> tableColumns,
        IReadOnlyList<LayerFieldConfiguration>? existingConfigurations = null)
    {
        var configMap = (existingConfigurations ?? Array.Empty<LayerFieldConfiguration>())
            .ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        var columnMap = tableColumns
            .GroupBy(column => column.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var merged = new List<MetadataV2Field>(existingFields.Count + tableColumns.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        var removed = new List<string>();
        var updated = new List<string>();

        foreach (var existing in existingFields)
        {
            seen.Add(existing.Name);
            configMap.TryGetValue(existing.Name, out var storedConfig);
            var preservedAlias = storedConfig is not null ? storedConfig.Alias : existing.Alias;
            var preservedDomain = storedConfig is not null ? storedConfig.Domain : existing.Domain;
            var preservedHidden = storedConfig is not null ? storedConfig.Hidden : existing.Hidden;

            if (columnMap.TryGetValue(existing.Name, out var column))
            {
                var wasRemoved = IsFieldMarkedRemoved(existing);
                var nextType = ResolveSyncedFieldType(existing.Type, column);
                var nextExtensions = wasRemoved
                    ? WithoutExtension(existing.Extensions, SchemaRemovedExtensionKey)
                    : existing.Extensions;
                var nextHidden = wasRemoved ? false : preservedHidden;

                var changed = !string.Equals(existing.Name, column.Name, StringComparison.Ordinal)
                    || existing.Type != nextType
                    || existing.Nullable != column.IsNullable
                    || existing.Length != column.MaxLength;

                merged.Add(existing with
                {
                    Name = column.Name,
                    Type = nextType,
                    Nullable = column.IsNullable,
                    Length = column.MaxLength,
                    SqlType = column.DataType,
                    Alias = preservedAlias,
                    Domain = preservedDomain,
                    Hidden = nextHidden,
                    Extensions = nextExtensions
                });

                if (wasRemoved)
                {
                    added.Add(column.Name);
                }
                else if (changed)
                {
                    updated.Add(column.Name);
                }
            }
            else
            {
                merged.Add(existing with
                {
                    Alias = preservedAlias,
                    Domain = preservedDomain,
                    Hidden = true,
                    Extensions = WithExtension(existing.Extensions, SchemaRemovedExtensionKey, TrueJsonElement)
                });
                removed.Add(existing.Name);
            }
        }

        foreach (var column in tableColumns)
        {
            if (column.IsInternalImportColumn || !seen.Add(column.Name))
            {
                continue;
            }

            merged.Add(new MetadataV2Field
            {
                Name = column.Name,
                Type = column.FieldType,
                Nullable = column.IsNullable,
                Length = column.MaxLength,
                SqlType = column.DataType,
                Hidden = false
            });
            added.Add(column.Name);
        }

        return new SchemaSyncMergeResult(merged, added, removed, updated);
    }

    private static MetadataV2FieldType ResolveSyncedFieldType(
        MetadataV2FieldType existingType,
        IntrospectedTableColumn column)
    {
        if (existingType == MetadataV2FieldType.Decimal
            && (column.DataType.Equals("numeric", StringComparison.OrdinalIgnoreCase)
                || column.DataType.Equals("decimal", StringComparison.OrdinalIgnoreCase)))
        {
            return MetadataV2FieldType.Decimal;
        }

        if (existingType == MetadataV2FieldType.TimestampOffset
            && column.DataType.Equals("timestamp with time zone", StringComparison.OrdinalIgnoreCase))
        {
            return MetadataV2FieldType.TimestampOffset;
        }

        return column.FieldType;
    }

    private static List<LayerFieldConfigurationUpdate> BuildFieldStoreSyncUpdates(
        IReadOnlyList<LayerFieldConfiguration> existingConfigurations,
        SchemaSyncMergeResult mergeResult)
    {
        if (existingConfigurations.Count == 0)
        {
            return [];
        }

        var configMap = existingConfigurations.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        var updates = new List<LayerFieldConfigurationUpdate>();
        foreach (var field in mergeResult.Fields)
        {
            if (!configMap.TryGetValue(field.Name, out var config))
            {
                continue;
            }

            if (config.Hidden != field.Hidden)
            {
                updates.Add(new LayerFieldConfigurationUpdate(
                    field.Name,
                    config.Alias,
                    config.Domain,
                    field.Hidden));
            }
        }

        return updates;
    }

    private static Dictionary<string, JsonElement> WithExtension(
        IReadOnlyDictionary<string, JsonElement> existing,
        string key,
        JsonElement value)
    {
        var copy = existing.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        copy[key] = value;
        return copy;
    }

    private static Dictionary<string, JsonElement> WithoutExtension(
        IReadOnlyDictionary<string, JsonElement> existing,
        string key)
    {
        var copy = existing.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        copy.Remove(key);
        return copy;
    }

    // The graph is written before the field store so a graph failure does not leave alias, domain, and hidden rows committed.
    internal static async Task<AdminLayerFieldApplyResult> ApplyUpdatedFieldConfigurationsAsync(
        IMetadataV2GraphStore graphStore,
        ILayerFieldConfigurationStore fieldConfigurationStore,
        int storageLayerId,
        IReadOnlyList<LayerFieldConfigurationUpdate> updates,
        CancellationToken cancellationToken)
    {
        var preview = AdminLayerConfigurationTargets.Resolve(
            await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false),
            storageLayerId);
        if (preview.IsAmbiguous)
        {
            return AdminLayerFieldApplyResult.Ambiguous(preview.ConflictDetail!);
        }

        var existing = await fieldConfigurationStore.GetFieldConfigurationsAsync(storageLayerId, cancellationToken)
            .ConfigureAwait(false);
        var configurations = MergeFieldConfigurations(existing, updates);
        var written = await AdminLayerConfigurationTargets.WriteAsync(
            graphStore,
            storageLayerId,
            resource => ApplyFieldConfigurations(resource, configurations),
            cancellationToken).ConfigureAwait(false);
        if (written.IsAmbiguous)
        {
            return AdminLayerFieldApplyResult.Ambiguous(written.ConflictDetail!);
        }

        var stored = await fieldConfigurationStore.UpdateFieldConfigurationsAsync(
                storageLayerId,
                updates,
                cancellationToken)
            .ConfigureAwait(false);
        return new AdminLayerFieldApplyResult(false, null, stored);
    }

    private static List<LayerFieldConfiguration> MergeFieldConfigurations(
        IReadOnlyList<LayerFieldConfiguration> existing,
        IReadOnlyList<LayerFieldConfigurationUpdate> updates)
    {
        var updateMap = new Dictionary<string, LayerFieldConfigurationUpdate>(StringComparer.OrdinalIgnoreCase);
        foreach (var update in updates)
        {
            updateMap[update.Name] = update;
        }

        var merged = new List<LayerFieldConfiguration>(existing.Count);
        foreach (var field in existing)
        {
            if (!updateMap.TryGetValue(field.Name, out var update))
            {
                merged.Add(field);
                continue;
            }

            merged.Add(field with
            {
                Alias = update.Alias,
                Domain = update.Domain,
                Hidden = update.Hidden ?? field.Hidden,
            });
        }

        return merged;
    }

    private static MetadataV2Object ApplyFieldConfigurations(
        MetadataV2Object resource,
        IReadOnlyList<LayerFieldConfiguration> configurations)
    {
        var configurationMap = configurations.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        var fields = resource.SchemaFields
            .Select(field => configurationMap.TryGetValue(field.Name, out var configuration)
                ? field with
                {
                    Alias = configuration.Alias,
                    Domain = configuration.Domain,
                    Hidden = configuration.Hidden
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
    public static AdminLayerFieldApplyResult Ambiguous(string detail)
        => new(true, detail, Array.Empty<LayerFieldConfiguration>());
}

internal sealed record SchemaSyncMergeResult(
    IReadOnlyList<MetadataV2Field> Fields,
    IReadOnlyList<string> AddedFields,
    IReadOnlyList<string> RemovedFields,
    IReadOnlyList<string> UpdatedFields);
