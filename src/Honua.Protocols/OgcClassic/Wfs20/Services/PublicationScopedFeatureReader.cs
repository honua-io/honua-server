// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

// One transaction can address rows of the same resource through several layers. A row is returned
// only when every layer it is addressed through serves it.
internal sealed class PublicationScopedFeatureReader(
    IFeatureReader inner,
    ILookup<long, MetadataV2Layer> publicationsByRow) : IFeatureReader
{
    public async Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        if (query.ObjectIds is not { IsDefaultOrEmpty: false } objectIds)
        {
            return await inner.QueryAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        }

        var served = objectIds.Where(publicationsByRow.Contains).ToHashSet();
        var rows = new Dictionary<long, Feature>();
        foreach (var addressed in RowsByPublication(objectIds))
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(addressed.Key);
            var ids = addressed.ToImmutableArray();
            var page = await inner.QueryAsync(layerId, query with { ObjectIds = ids, Limit = ids.Length }, cancellationToken).ConfigureAwait(false);
            var found = page.Items.IsDefault ? [] : page.Items;
            served.ExceptWith(ids.Except(found.Select(static row => row.Id)));
            foreach (var row in found)
            {
                rows[row.Id] = row;
            }
        }

        var visible = rows.Values.Where(row => served.Contains(row.Id)).ToImmutableArray();
        return QueryResult<Feature>.Create(visible.Length, visible);
    }

    public Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
        => inner.GetAsync(layerId, featureId, cancellationToken);

    public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => inner.QueryFlatGeobufAsync(layerId, query, cancellationToken);

    public Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => inner.QueryObjectIdsAsync(layerId, query, cancellationToken);

    public Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => inner.CountAsync(layerId, query, cancellationToken);

    public Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
        => inner.GetExtentAsync(layerId, query, cancellationToken);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => inner.QueryStatisticsAsync(layerId, query, cancellationToken);

    public Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId, string fieldName, TemporalPropertyType propertyType, CancellationToken cancellationToken = default)
        => inner.GetTemporalExtentAsync(layerId, fieldName, propertyType, cancellationToken);

    public Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
        => inner.GetEstimatesAsync(layerId, cancellationToken);

    public Task<QueryResult<Feature>> QueryTopFeaturesAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => inner.QueryTopFeaturesAsync(layerId, query, cancellationToken);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
        int layerId, FeatureQuery query, DateBinDefinition dateBin, CancellationToken cancellationToken = default)
        => inner.QueryDateBinsAsync(layerId, query, dateBin, cancellationToken);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
        int layerId, FeatureQuery query, BinDefinition binDefinition, CancellationToken cancellationToken = default)
        => inner.QueryBinsAsync(layerId, query, binDefinition, cancellationToken);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
        int layerId, FeatureQuery query, H3AggregationQuery h3Query, CancellationToken cancellationToken = default)
        => inner.QueryH3Async(layerId, query, h3Query, cancellationToken);

    private IEnumerable<IGrouping<MetadataV2Layer, long>> RowsByPublication(ImmutableArray<long> objectIds)
        => objectIds
            .SelectMany(id => publicationsByRow[id].Select(publication => (Id: id, Publication: publication)))
            .GroupBy(static addressed => addressed.Publication, static addressed => addressed.Id);
}
