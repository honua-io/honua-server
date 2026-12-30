// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.SpatialAnalytics.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Core.Queries.Filters;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.SpatialAnalytics;

internal sealed class PostgresSpatialAnalyticsReader : ISpatialAnalyticsReader
{
    private readonly IFeatureQueryBuilder _queryBuilder;
    private readonly IFeatureDataAccess _dataAccess;
    private readonly IFeatureCacheManager _cacheManager;
    private readonly LayerReadSecurityResolver _readSecurity;
    private readonly IMetadataV2GraphProvider? _v2Provider;

    public PostgresSpatialAnalyticsReader(
        IFeatureQueryBuilder queryBuilder,
        IFeatureDataAccess dataAccess,
        IFeatureCacheManager cacheManager,
        IMetadataV2GraphProvider? v2Provider = null,
        IFilterExpressionService? filterExpressionService = null,
        IRowLevelSecurityFilterSource? rlsFilterSource = null,
        IFieldMaskSource? fieldMaskSource = null)
    {
        _queryBuilder = queryBuilder ?? throw new ArgumentNullException(nameof(queryBuilder));
        _dataAccess = dataAccess ?? throw new ArgumentNullException(nameof(dataAccess));
        _cacheManager = cacheManager ?? throw new ArgumentNullException(nameof(cacheManager));
        _v2Provider = v2Provider;
        _readSecurity = new LayerReadSecurityResolver(v2Provider, filterExpressionService, rlsFilterSource, fieldMaskSource);
    }

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryClustersAsync(
        int layerId,
        FeatureQuery query,
        ClusterQuery clusterQuery,
        CancellationToken cancellationToken = default)
    {
        await EnsureServerManagedAsync(layerId, LayerDefinitionFilterScope.Current, cancellationToken).ConfigureAwait(false);
        query = await _readSecurity.ApplyAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        FeatureQuerySecurity.ValidateClusters(query, clusterQuery);
        var geometryStorageType = await _cacheManager
            .GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var sqlQuery = _queryBuilder.BuildClusterQuery(layerId, query, clusterQuery, geometryStorageType);
        return await _dataAccess
            .ExecuteStatisticsQueryAsync(sqlQuery, query, layerId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QuerySpatialJoinAsync(
        int targetLayerId,
        FeatureQuery targetQuery,
        SpatialJoinQuery joinQuery,
        CancellationToken cancellationToken = default)
    {
        await EnsureServerManagedAsync(targetLayerId, LayerDefinitionFilterScope.Current, cancellationToken).ConfigureAwait(false);
        await EnsureServerManagedAsync(
            joinQuery.JoinLayerId,
            joinQuery.JoinPublication ?? LayerDefinitionFilterScope.Current,
            cancellationToken).ConfigureAwait(false);
        targetQuery = await _readSecurity.ApplyAsync(targetLayerId, targetQuery, cancellationToken).ConfigureAwait(false);

        // The join layer carries its own read policy. Its enforced row filter (permanent
        // filter AND row-level security) is applied on the join side of the LEFT JOIN so
        // matchCount, carry fields and join-side statistics only aggregate rows a direct
        // query of the join layer would return; its field masks decide which join-layer
        // fields carryFields / outStatistics may name.
        using var joinFilterScope = LayerDefinitionFilterScope.NameOrKeep(joinQuery.JoinPublication);
        var joinLayerFilter = await _readSecurity
            .ResolveEnforcedSqlFilterAsync(joinQuery.JoinLayerId, cancellationToken)
            .ConfigureAwait(false);
        var joinLayerMaskedFields = await _readSecurity
            .ResolveMaskedFieldsAsync(joinQuery.JoinLayerId, cancellationToken)
            .ConfigureAwait(false);
        FeatureQuerySecurity.ValidateSpatialJoin(targetQuery, joinQuery, joinLayerMaskedFields);

        var geometryStorageType = await _cacheManager
            .GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);

        CoreParameterizedQuery sqlQuery;
        if (joinLayerFilter is null)
        {
            sqlQuery = _queryBuilder.BuildSpatialJoinQuery(
                targetLayerId, targetQuery, joinQuery, geometryStorageType);
        }
        else if (_queryBuilder is FeatureQueryBuilder postgresQueryBuilder)
        {
            sqlQuery = postgresQueryBuilder.BuildSpatialJoinQuery(
                targetLayerId, targetQuery, joinQuery, joinLayerFilter, geometryStorageType);
        }
        else
        {
            // Only the PostgreSQL builder can place the join layer's filter on the join
            // side. Refuse rather than run the join without it.
            throw new InvalidOperationException(
                "The join layer has an enforced row filter that the configured query builder cannot apply.");
        }

        return await _dataAccess
            .ExecuteStatisticsQueryAsync(sqlQuery, targetQuery, targetLayerId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBufferAggregateAsync(
        int layerId,
        FeatureQuery query,
        BufferAggregateQuery bufferQuery,
        CancellationToken cancellationToken = default)
    {
        await EnsureServerManagedAsync(layerId, LayerDefinitionFilterScope.Current, cancellationToken).ConfigureAwait(false);
        query = await _readSecurity.ApplyAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        FeatureQuerySecurity.ValidateBufferAggregate(query, bufferQuery);
        var geometryStorageType = await _cacheManager
            .GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var sqlQuery = _queryBuilder.BuildBufferAggregateQuery(
            layerId, query, bufferQuery, geometryStorageType);
        return await _dataAccess
            .ExecuteStatisticsQueryAsync(sqlQuery, query, layerId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDensityAsync(
        int layerId,
        FeatureQuery query,
        DensityQuery densityQuery,
        CancellationToken cancellationToken = default)
    {
        await EnsureServerManagedAsync(layerId, LayerDefinitionFilterScope.Current, cancellationToken).ConfigureAwait(false);
        query = await _readSecurity.ApplyAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        FeatureQuerySecurity.ValidateDensity(query, densityQuery);
        var geometryStorageType = await _cacheManager
            .GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var sqlQuery = _queryBuilder.BuildDensityQuery(layerId, query, densityQuery, geometryStorageType);
        return await _dataAccess
            .ExecuteStatisticsQueryAsync(sqlQuery, query, layerId, cancellationToken)
            .ConfigureAwait(false);
    }

    // The analytics SQL reads the server's own features table, so a layer published from a customer's table is
    // refused rather than answered from its publish-time copy.
    private async Task EnsureServerManagedAsync(
        int layerId,
        MetadataV2Layer? publication,
        CancellationToken cancellationToken)
    {
        if (_v2Provider is null)
        {
            return;
        }

        var snapshot = await _v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (StorageLayerFeatureReaders.IsPublicationSourceBacked(snapshot, layerId, publication))
        {
            throw new NotSupportedException(
                "Spatial analytics are not supported for layers published from a connected table yet.");
        }
    }
}
