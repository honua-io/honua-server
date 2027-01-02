// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal readonly record struct AttachmentParentFilter(string? Where, SqlFragment? SqlFilter)
{
    internal static AttachmentParentFilter None => default;
}

internal static partial class AttachmentEndpoints
{
    [RequiresPublishedLayerScope]
    internal static async Task<long[]> FilterVisibleAttachmentParentsAsync(
        IFeatureReader reader,
        int layerId,
        long[] featureIds,
        AttachmentParentFilter filter,
        CancellationToken cancellationToken)
    {
        // Stay below Oracle's 1000-item IN limit, SQL Server's 2100 total parameters,
        // and the federated GSR reader's 2000-ID limit, with room for filter values.
        const int parentBatchSize = 500;
        var useSqlFilter = filter.SqlFilter is not null && SupportsSqlFilter(reader);
        var where = useSqlFilter || string.IsNullOrWhiteSpace(filter.Where) ? null : filter.Where;
        var sqlFilter = useSqlFilter ? filter.SqlFilter : null;

        var allowed = new HashSet<long>();
        var queries = featureIds.Chunk(parentBatchSize).Select(batch => new FeatureQuery
        {
            ObjectIds = ImmutableArray.CreateRange(batch),
            Where = where,
            SqlFilter = sqlFilter,
            ExcludeAttributes = true
        });
        foreach (var query in queries)
        {
            var matches = await reader.QueryObjectIdsAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            allowed.UnionWith(matches);
        }

        return Array.FindAll(featureIds, allowed.Contains);
    }

    private static bool SupportsSqlFilter(IFeatureReader reader)
    {
        if (reader is IFeatureDataProvider provider)
        {
            return DataProviderNames.Normalize(provider.ProviderName)
                is DataProviderNames.Postgis or DataProviderNames.PostgreSql;
        }

        // Connection-bound PostGIS readers (PostgresStorageMappedFeatureReader) implement
        // IStreamingFeatureStore without IFeatureDataProvider; non-PostGIS providers implement
        // IFeatureDataProvider.
        return reader is IStreamingFeatureStore;
    }

    internal static Dictionary<long, long> VisibleAttachmentStorageIds(
        IReadOnlyList<long> publicObjectIds,
        IReadOnlyDictionary<long, long> storageIdByPublicObjectId,
        IReadOnlyCollection<long> visibleStorageIds)
    {
        var visible = visibleStorageIds as ISet<long> ?? visibleStorageIds.ToHashSet();
        var result = new Dictionary<long, long>(publicObjectIds.Count);
        foreach (var publicObjectId in publicObjectIds)
        {
            if (storageIdByPublicObjectId.TryGetValue(publicObjectId, out var storageId) &&
                visible.Contains(storageId))
            {
                result[publicObjectId] = storageId;
            }
        }

        return result;
    }

    private static async Task HandleAttachmentInfos(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;
        requestedFormat = await GeoServicesRequestValueHelpers.ReadFormValueOrDefaultAsync(
            context.Request, "f", requestedFormat, context.RequestAborted).ConfigureAwait(false);
        if (!FeatureServerEndpoints.TryValidateOutputFormat(
                requestedFormat,
                FeatureServerEndpoints.JsonOnlyFormats,
                out _,
                out var formatError))
        {
            await StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Invalid query parameters",
                    [formatError ?? "Output format is not supported."])
                .ExecuteAsync(context);
            return;
        }

        if (!context.Request.RouteValues.TryGetValue("featureId", out var featureIdObj) ||
            !long.TryParse(featureIdObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "Feature ID must be a valid long integer");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            resource.Value.StorageLayerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.GetAttachmentInfosAsync(
            context,
            resource.Value.StorageLayerId,
            featureId,
            attachmentStore,
            logger,
            context.RequestAborted,
            feature.Value.Id);

        await result.ExecuteAsync(context);
    }

    private static async Task HandleDownloadAttachment(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;

        if (!context.Request.RouteValues.TryGetValue("featureId", out var featureIdObj) ||
            !long.TryParse(featureIdObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "Feature ID must be a valid long integer");
            return;
        }

        if (!context.Request.RouteValues.TryGetValue("attachmentId", out var attachmentIdObj) ||
            !long.TryParse(attachmentIdObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var attachmentId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "Attachment ID must be a valid long integer");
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

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.DownloadAttachmentAsync(
            context,
            layerId,
            featureId,
            attachmentId,
            attachmentStore,
            logger,
            context.RequestAborted,
            feature.Value.Id);

        await result.ExecuteAsync(context);
    }

    [RequiresPublishedLayerScope]
    internal static async Task<Feature?> RequireAttachmentFeatureAsync(
        HttpContext context,
        IFeatureReader featureReader,
        IFilterExpressionService filterExpressionService,
        MetadataV2Object resource,
        int storageLayerId,
        long publicObjectId,
        CancellationToken cancellationToken)
    {
        Feature? feature;
        try
        {
            feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(
                featureReader,
                filterExpressionService,
                resource,
                storageLayerId,
                publicObjectId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, ex.Message).ConfigureAwait(false);
            return null;
        }

        // Resolving a custom object id reads through the row query, which can still see a
        // stale default-store row. Apply the same published-source visibility check as
        // queryAttachments so a parent removed from the bound table stays hidden.
        if (feature is not null &&
            (await FilterVisibleAttachmentParentsAsync(
                featureReader,
                storageLayerId,
                [feature.Value.Id],
                AttachmentParentFilter.None,
                cancellationToken).ConfigureAwait(false)).Length == 0)
        {
            feature = null;
        }

        if (feature is null)
        {
            await StandardErrorHelpers.CreateNotFound(context, $"Feature {publicObjectId} not found")
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return null;
        }

        return feature;
    }
}
