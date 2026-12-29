// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct JsonPlanBatch(List<GeoJsonFeature> Features, Feature? SingleFeature)
    {
        public (IResult Body, int Count)? BufferedPage { get; init; }
    }

    // Only a single plan owns the entire response and its matched count.
    private static bool CanBufferJsonPlan(LayerQueryPlan plan, IFeatureReader reader, GeoJsonPageFormat page)
        => page.NumberMatched.HasValue && reader is IPagedFeatureReader &&
            plan.Descriptor.Resource.ReadGeometryType() == MetadataV2GeometryType.Point;

    private async Task<JsonPlanBatch> ReadJsonPlanBatchAsync(
        LayerQueryPlan plan,
        GeoJsonPageFormat page,
        CancellationToken cancellationToken)
    {
        var features = new List<GeoJsonFeature>();
        var reader = ReaderFor(plan);

        if (reader is IGeoJsonFeatureStore geoJsonFeatureStore && !NeedsStoredRowForETag(plan.Descriptor.Resource, plan.RequestedQuery))
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(plan.Descriptor.Publication);
            var result = await geoJsonFeatureStore.QueryGeoJsonAsync(plan.Descriptor.StorageLayerId, plan.Query, cancellationToken);
            foreach (var feature in result.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                features.Add(CreateGeoJsonFeature(feature, page.Projection));
            }

            return new JsonPlanBatch(features, null);
        }

        var rows = plan.FirstPage.IsDefault
            ? await QuerySourceRowsAsync(plan, plan.Query, cancellationToken).ConfigureAwait(false)
            : plan.FirstPage;
        Feature? singleFeature = rows.Length == 1 ? rows[0] : null;
        if (CanBufferJsonPlan(plan, reader, page) &&
            TryBufferGeoJsonPage(rows, page, cancellationToken) is { } body)
        {
            return new JsonPlanBatch(features, singleFeature) { BufferedPage = (body, rows.Length) };
        }

        foreach (var feature in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            features.Add(CreateGeoJsonFeature(feature, page.Projection));
        }

        return new JsonPlanBatch(features, singleFeature);
    }

    [RequiresPublishedLayerScope]
    private async Task<PagedGetFeatureResult> BuildPagedCsvResultAsync(
        PagedGetFeatureInput input,
        CancellationToken cancellationToken)
    {
        if (input.Reader is not IPagedFeatureReader pagedFeatureReader)
        {
            throw new InvalidOperationException("Paged feature queries are not supported by the configured feature store.");
        }

        var result = await pagedFeatureReader.QueryPageAsync(input.Descriptor.StorageLayerId, input.Query, cancellationToken);
        var exposed = OgcExposedFieldMapping.For(input.Descriptor.Resource, input.Descriptor.Publication.FieldAliases);
        var attributeFields = GetProjectedAttributeFields(input.Descriptor.Resource, input.RequestedOutFields ?? input.Query.OutFields).ToArray();
        var includeGeometry = HasGeometry(input.Descriptor.Resource);
        var shape = new WfsCsvShape(input.Descriptor, attributeFields, exposed) { IncludeGeometry = includeGeometry };
        var csv = WriteCsvHeader(new WfsCsvColumns([.. attributeFields.Select(exposed.ExposedNameOf)]) { IncludeGeometry = includeGeometry });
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
        FeatureQuery Query);

    private static void TryApplyPagedSingleFeatureETag(
        HttpContext context,
        PagedETagTarget target,
        PagedGetFeatureResult pagedResult)
    {
        if (pagedResult.ReturnedCount != 1 ||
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
        if (!NeedsStoredRowForETag(source.Resource, source.Query))
        {
            return;
        }

        // Hash the exact storage-SRID snapshot serialized in this response; never re-read.
        context.Response.Headers.ETag = FeatureVersionToken.Compute(
            source.Snapshot,
            source.Resource);
    }

    // The version token hashes the stored geometry bytes, which GML and GeoJSON encoded by the database
    // do not carry, so a request for one whole feature in the storage CRS reads the row itself.
    private static bool NeedsStoredRowForETag(MetadataV2Object resource, FeatureQuery query)
    {
        if (query.ObjectIds is not { Length: 1 }
            || query.OutFields is { IsDefaultOrEmpty: false }
            || query.ExcludeAttributes
            || query.ExcludeGeometry)
        {
            return false;
        }

        var storageSrid = resource.ReadSrid() ?? query.SpatialReferenceSrid;
        return !query.OutputSrid.HasValue || !storageSrid.HasValue || query.OutputSrid == storageSrid;
    }
}
