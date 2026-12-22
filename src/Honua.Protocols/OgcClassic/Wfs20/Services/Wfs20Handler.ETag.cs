// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct JsonPlanBatch(List<GeoJsonFeature> Features, Feature? SingleFeature);

    private async Task<JsonPlanBatch> ReadJsonPlanBatchAsync(
        LayerQueryPlan plan,
        CancellationToken cancellationToken)
    {
        var features = new List<GeoJsonFeature>();
        // GeoJSON positions are always longitude,latitude (RFC 7946 §3.1.1);
        // OutputAxisOrder applies only to GML serialization.
        const AxisOrder axisOrder = AxisOrder.EastNorth;
        var buildOptions = GeoJsonFeatureBaseBuilder.PrepareOptions(plan.Descriptor.Resource,
            new GeoJsonFeatureBuildOptions(
                ProjectedProperties: GetProjectedProperties(plan.Query),
                IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(plan.Descriptor.Resource),
                IdFactory: featureId => BuildFeatureId(plan.Descriptor, featureId)));
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(plan.Descriptor.Publication);
        var reader = ReaderFor(plan);

        if (reader is IGeoJsonFeatureStore geoJsonFeatureStore)
        {
            var result = await geoJsonFeatureStore.QueryGeoJsonAsync(plan.Descriptor.StorageLayerId, plan.Query, cancellationToken);
            foreach (var feature in result.Items)
            {
                features.Add(CreateGeoJsonFeature(feature, plan.Descriptor.Resource, axisOrder, buildOptions));
            }

            return new JsonPlanBatch(features, null);
        }

        var rows = await QuerySourceRowsAsync(plan, plan.Query, cancellationToken).ConfigureAwait(false);
        foreach (var feature in rows)
        {
            features.Add(CreateGeoJsonFeature(feature, plan.Descriptor.Resource, axisOrder, buildOptions));
        }

        return new JsonPlanBatch(features, rows.Length == 1 ? rows[0] : null);
    }

    private async Task<PagedGetFeatureResult> BuildPagedCsvResultAsync(
        PagedGetFeatureInput input,
        CancellationToken cancellationToken)
    {
        if (input.Reader is not IPagedFeatureReader pagedFeatureReader)
        {
            throw new InvalidOperationException("Paged feature queries are not supported by the configured feature store.");
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(input.Descriptor.Publication);
        var result = await pagedFeatureReader.QueryPageAsync(input.Descriptor.StorageLayerId, input.Query, cancellationToken);
        var attributeFields = GetProjectedAttributeFields(input.Descriptor.Resource, input.RequestedOutFields ?? input.Query.OutFields).ToArray();
        var includeGeometry = HasGeometry(input.Descriptor.Resource);
        var shape = new WfsCsvShape(input.Descriptor, attributeFields) { IncludeGeometry = includeGeometry };
        var csv = WriteCsvHeader(new WfsCsvColumns([.. attributeFields.Select(static field => field.Name)]) { IncludeGeometry = includeGeometry });
        AppendCsvRows(csv, shape, result.Items);

        return new PagedGetFeatureResult(
            Results.Content(csv.ToString(), MediaTypes.Csv, Encoding.UTF8),
            result.Items.Length,
            FormatNumberMatched(result.TotalCount))
        {
            SingleFeature = result.Items.Length == 1 ? result.Items[0] : null
        };
    }

    private readonly record struct SingleFeatureETagSource(
        MetadataV2Object Resource,
        FeatureQuery Query,
        Feature Snapshot);

    private readonly record struct PagedETagTarget(
        MetadataV2Object Resource,
        FeatureQuery Query,
        string? ResourceId);

    private static void TryApplyPagedSingleFeatureETag(
        HttpContext context,
        PagedETagTarget target,
        PagedGetFeatureResult pagedResult)
    {
        if (string.IsNullOrWhiteSpace(target.ResourceId) ||
            pagedResult.ReturnedCount != 1 ||
            pagedResult.SingleFeature is not { } pagedSingle)
        {
            return;
        }

        TrySetSingleFeatureETag(context, new SingleFeatureETagSource(target.Resource, target.Query, pagedSingle));
    }

    private static void TrySetSingleFeatureETag(
        HttpContext context,
        SingleFeatureETagSource source)
    {
        var query = source.Query;
        if (!query.ObjectIds.HasValue || query.ObjectIds.Value.Length != 1)
        {
            return;
        }

        if (query.OutFields is { IsDefaultOrEmpty: false })
        {
            return;
        }

        var storageSrid = source.Resource.ReadSrid() ?? query.SpatialReferenceSrid;
        if (query.OutputSrid.HasValue && storageSrid.HasValue && query.OutputSrid != storageSrid)
        {
            return;
        }

        // Hash the exact storage-SRID snapshot serialized in this response; never re-read.
        context.Response.Headers.ETag = FeatureVersionToken.Compute(
            source.Snapshot,
            source.Resource.HiddenSchemaFieldNames());
    }
}
