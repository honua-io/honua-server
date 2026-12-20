// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

// Schema sync is the source refresh of a layer's registered connection: one transaction rewrites the layer's
// fields and catalog graph, and the response names the fields that changed and the source columns still unpublished.
// A sync never publishes a new column on its own: the caller names the columns to add.
internal static partial class AdminLayerFieldConfigurationEndpoints
{
    private static async Task<IResult> HandleSyncLayerSchema(int storageLayerId, LayerSyncSchemaRequest? request, HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var layerResult = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync((storageLayerId, context), resourceValidator, cancellationToken).ConfigureAwait(false);
        if (layerResult.Problem != null || layerResult.Resource == null)
        {
            return layerResult.Problem!;
        }

        var graphStore = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var connectionKey = ResolveSourceConnectionKey(snapshot, layerResult.Resource, storageLayerId);
        if (connectionKey is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                $"Layer {storageLayerId} is not read from a table on a registered connection, so it has no source schema to sync.");
        }

        var baseline = new SchemaSyncBaseline(storageLayerId, layerResult.Resource.SchemaFields);
        return await LayerPublishingEndpoints.RefreshLayerFeaturesAsync(
                new LayerFeatureRefreshTarget(connectionKey, storageLayerId) { ColumnsToPublish = request?.AddFields ?? [] },
                context,
                (refreshContext, refreshed) => RespondWithSyncedSchemaAsync(baseline, refreshContext, refreshed))
            .ConfigureAwait(false);
    }

    private static string? ResolveSourceConnectionKey(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource, int storageLayerId)
    {
        var binding = AdminLayerTableTargetResolver.FindStorageBinding(snapshot, resource, storageLayerId);
        return binding is null
               || binding.StorageType is not (MetadataV2StorageType.RelationalTable or MetadataV2StorageType.SqlView)
               || AdminLayerTableTargetResolver.IsServerDatabase(AdminLayerTableTargetResolver.FindConnection(snapshot, binding), binding)
            ? null
            : binding.ConnectionId;
    }

    private static async Task<IResult> RespondWithSyncedSchemaAsync(
        SchemaSyncBaseline baseline, HttpContext context, MaterializedFeatureRefreshResult refreshed)
    {
        await LayerPublishingEndpoints.ClearRecordedSourceChangeAsync(context, refreshed).ConfigureAwait(false);
        var services = context.RequestServices;
        var snapshot = await services.GetRequiredService<IMetadataV2GraphStore>().GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var synced = AdminLayerConfigurationTargets.Resolve(snapshot, baseline.StorageLayerId).Resource;
        if (synced is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, $"Layer {baseline.StorageLayerId} not found.");
        }

        var configurations = await services.GetRequiredService<ILayerFieldConfigurationStore>()
            .GetFieldConfigurationsAsync(baseline.StorageLayerId, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(
            ApiResponse<LayerSyncSchemaResponse>.CreateSuccess(
                DescribeSchemaSync(baseline, new SyncedLayer(synced, refreshed.UnpublishedSourceColumns), configurations)),
            LayerFieldConfigurationJsonContext.Default.ApiResponseLayerSyncSchemaResponse);
    }

    internal static LayerSyncSchemaResponse DescribeSchemaSync(
        SchemaSyncBaseline baseline, SyncedLayer synced, IReadOnlyList<LayerFieldConfiguration> configurations)
    {
        var before = baseline.Fields.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        var after = synced.Resource.SchemaFields.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        return new LayerSyncSchemaResponse
        {
            StorageLayerId = baseline.StorageLayerId,
            AddedFields = [.. after.Keys.Where(name => !before.ContainsKey(name))],
            RemovedFields = [.. before.Keys.Where(name => !after.ContainsKey(name))],
            UpdatedFields = [.. after.Values.Where(field => before.TryGetValue(field.Name, out var previous) && IsReshaped(previous, field))
                .Select(field => field.Name)],
            UnpublishedSourceColumns = synced.UnpublishedSourceColumns,
            Fields = BuildResponse(baseline.StorageLayerId, synced.Resource, configurations).Fields,
        };
    }

    private static bool IsReshaped(MetadataV2Field previous, MetadataV2Field current)
        => previous.Type != current.Type || previous.Nullable != current.Nullable || previous.Length != current.Length;
}

internal sealed record SchemaSyncBaseline(int StorageLayerId, IReadOnlyList<MetadataV2Field> Fields);

internal sealed record SyncedLayer(MetadataV2Object Resource, IReadOnlyList<string> UnpublishedSourceColumns);
