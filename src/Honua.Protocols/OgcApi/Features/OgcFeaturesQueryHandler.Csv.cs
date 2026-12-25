// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler
{
    private sealed record CsvStreamQuery(
        MetadataV2Object Resource,
        int LayerId,
        FeatureQuery Query)
    {
        public required string[] FieldNames { get; init; }
        public required OgcExposedFieldMapping ExposedFields { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public ImmutableHashSet<string>? ProjectedProperties { get; init; }
        public required string CrsUri { get; init; }
        public required string CollectionId { get; init; }
        public required ItemsPagingState Paging { get; init; }
        public ItemsCursorKey? CursorKey { get; init; }
        public MetadataV2Layer? Publication { get; init; }
    }

    private StreamingCsvItemsResult CreateStreamingCsvResult(
        IStreamingFeatureStore store,
        CsvStreamQuery query,
        CancellationToken cancellationToken)
    {
        return new StreamingCsvItemsResult(
            token => ReadCsvPageAsync(store, query, token),
            query,
            new CsvResponseOptions(query.FieldNames,
                query.ExposedFields.ExposedIdentifierName(query.Resource), cancellationToken))
        {
            Project = page => ProjectCsvFeatures(page, query)
        };
    }

    private sealed record CsvPage(IReadOnlyList<Feature> Features)
    {
        public bool HasMoreResults { get; init; }
    }

    // Links go in headers ahead of the rows, so the page and one probe row are read first.
    private static async Task<CsvPage> ReadCsvPageAsync(
        IStreamingFeatureStore store, CsvStreamQuery query, CancellationToken cancellationToken)
    {
        var limit = query.Paging.Limit;
        var features = new List<Feature>();
        await foreach (var feature in LayerDefinitionFilterScope
            .PushForStream(query.Publication, () => store.StreamFeaturesAsync(
                query.LayerId, query.Query with { Limit = limit + 1 }, cancellationToken))
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (features.Count == limit)
            {
                return new CsvPage(features) { HasMoreResults = true };
            }

            features.Add(feature);
        }

        return new CsvPage(features);
    }

    private IEnumerable<GeoJsonFeature> ProjectCsvFeatures(CsvPage page, CsvStreamQuery query)
    {
        var projection = new OgcFeatureProjection
        {
            Resource = query.Resource,
            AxisOrder = query.AxisOrder,
            GeometryServices = _geometryServices,
            ProjectedProperties = query.ProjectedProperties,
            ExposedFields = query.ExposedFields,
            Schema = new GeoJsonFeatureBaseBuilder.PreparedSchema(query.Resource, false)
        };
        return page.Features.Select(feature => ToOgcFeature(feature, projection));
    }

    private static void AppendCsvLinkHeaders(HttpContext context, CsvStreamQuery query, CsvPage page)
    {
        var basePath = $"{BaseUrlResolver.GetBaseUrl(context)}/ogc/features/collections/{Uri.EscapeDataString(query.CollectionId)}/items";
        AppendItemsLinkHeaders(
            context,
            new ItemsLinkTarget(context.Request, query.CollectionId, new ItemsLinkFormat(basePath, MediaTypes.Csv)),
            query.Paging with
            {
                HasMoreResults = page.HasMoreResults,
                NextCursor = page.Features.Count > 0 ? query.CursorKey?.Of(page.Features[^1]) : null
            });
    }

    private sealed class StreamingCsvItemsResult(
        Func<CancellationToken, Task<CsvPage>> readPage,
        CsvStreamQuery query,
        CsvResponseOptions options) : IResult
    {
        public required Func<CsvPage, IEnumerable<GeoJsonFeature>> Project { get; init; }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                httpContext.RequestAborted, options.CancellationToken);
            try
            {
                var page = await readPage(linkedCts.Token).ConfigureAwait(false);
                httpContext.Response.ContentType = $"{MediaTypes.Csv}; charset=utf-8";
                httpContext.Response.Headers["Content-Crs"] = FormatContentCrs(query.CrsUri);
                AppendCsvLinkHeaders(httpContext, query, page);
                await OgcResponseFormatter.StreamCsvResponseAsync(
                    httpContext.Response.BodyWriter.AsStream(leaveOpen: true),
                    Project(page).ToAsyncEnumerable(), options with { CancellationToken = linkedCts.Token });
            }
            catch (Exception exception) when (!httpContext.Response.HasStarted &&
                exception is not (OperationCanceledException or OutOfMemoryException))
            {
                var result = StandardErrorHelpers.CreateLoggedQueryFailure(
                    httpContext, exception, "An error occurred while retrieving items.");
                await result.ExecuteAsync(httpContext);
            }
        }
    }
}
