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
        public MetadataV2Layer? Publication { get; init; }
    }

    private StreamingCsvItemsResult CreateStreamingCsvResult(
        IStreamingFeatureStore store,
        CsvStreamQuery query,
        CancellationToken cancellationToken)
    {
        return new StreamingCsvItemsResult(
            token => StreamCsvFeaturesAsync(store, query, token),
            new CsvResponseOptions(query.FieldNames,
                query.ExposedFields.ExposedIdentifierName(query.Resource), cancellationToken),
            query.CrsUri);
    }

    private async IAsyncEnumerable<GeoJsonFeature> StreamCsvFeaturesAsync(
        IStreamingFeatureStore store,
        CsvStreamQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken)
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
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(query.Publication);
        await foreach (var feature in store.StreamFeaturesAsync(query.LayerId, query.Query, cancellationToken)
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return ToOgcFeature(feature, projection);
        }
    }

    private sealed class StreamingCsvItemsResult(
        Func<CancellationToken, IAsyncEnumerable<GeoJsonFeature>> features,
        CsvResponseOptions options,
        string crsUri) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                httpContext.RequestAborted, options.CancellationToken);
            httpContext.Response.ContentType = $"{MediaTypes.Csv}; charset=utf-8";
            httpContext.Response.Headers["Content-Crs"] = FormatContentCrs(crsUri);
            try
            {
                await OgcResponseFormatter.StreamCsvResponseAsync(
                    httpContext.Response.BodyWriter.AsStream(leaveOpen: true),
                    features(linkedCts.Token), options with { CancellationToken = linkedCts.Token });
            }
            catch (Exception exception) when (!httpContext.Response.HasStarted &&
                exception is not (OperationCanceledException or OutOfMemoryException))
            {
                var result = StandardErrorHelpers.CreateQueryFailure(
                    httpContext, exception, "An error occurred while retrieving items.");
                await result.ExecuteAsync(httpContext);
            }
        }
    }
}
