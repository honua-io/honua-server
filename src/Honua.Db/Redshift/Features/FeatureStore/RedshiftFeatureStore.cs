// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Redshift.Features.FeatureStore.Services;

namespace Honua.Db.Redshift.Features.FeatureStore;

internal sealed class RedshiftFeatureStore : IFeatureDataProvider, IFeatureReader, IBindableFeatureDataProvider
{
    private static readonly FeatureProviderCapabilities _capabilities = new()
    {
        SupportsQuery = true,
        SupportsCount = true,
        SupportsExtent = true,
        SupportsStatistics = true,
        Edits = FeatureProviderEditCapabilities.ReadOnly,
        Outputs = new FeatureProviderOutputCapabilities
        {
            SupportsStreamingGeoJson = false,
            SupportsNativeMvt = false,
            SupportsNativeFlatGeobuf = false,
            SupportsNativeGeobuf = false,
            SupportsNativeGml = false
        }
    };

    private readonly RedshiftFeatureDataAccess _dataAccess;
    private readonly FeatureProviderBinding? _binding;
    private readonly RedshiftConnectionTarget _connectionTarget;
    private readonly LayerReadSecurityResolver _readSecurity;

    public RedshiftFeatureStore(RedshiftFeatureDataAccess dataAccess, LayerReadSecurityResolver readSecurity)
        : this(dataAccess, readSecurity, binding: null)
    {
    }

    private RedshiftFeatureStore(
        RedshiftFeatureDataAccess dataAccess,
        LayerReadSecurityResolver readSecurity,
        FeatureProviderBinding? binding)
    {
        _dataAccess = dataAccess ?? throw new ArgumentNullException(nameof(dataAccess));
        _readSecurity = readSecurity ?? throw new ArgumentNullException(nameof(readSecurity));
        _binding = binding;
        _connectionTarget = new RedshiftConnectionTarget(binding?.Connection, binding?.StorageBinding.ConnectionId);
    }

    public string ProviderName => DataProviderNames.Redshift;

    public FeatureProviderCapabilities Capabilities => _capabilities;

    public IFeatureReader Reader => this;

    public IFeatureWriter? Writer => null;

    public IFeatureReader CreateReaderForBinding(FeatureProviderBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        return new RedshiftFeatureStore(_dataAccess, _readSecurity, binding);
    }

    public async Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
    {
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var query = new FeatureQuery
        {
            ObjectIds = [featureId],
            Limit = 1
        };

        var sql = RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, query, attributeColumns);
        var features = await _dataAccess.ExecuteSelectAsync(mapping, sql, attributeColumns, _connectionTarget, cancellationToken).ConfigureAwait(false);
        return features.Length == 0 ? null : features[0];
    }

    public async Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);

        // Probe one extra row when a Limit is requested so HasMoreResults is reported correctly
        // without paying for a separate COUNT query. Guard against int.MaxValue overflow.
        var requestedLimit = query.Limit;
        var probeQuery = requestedLimit is > 0 and < int.MaxValue
            ? query with { Limit = requestedLimit.Value + 1 }
            : query;

        var sql = RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, probeQuery, attributeColumns);
        var features = await _dataAccess.ExecuteSelectAsync(mapping, sql, attributeColumns, _connectionTarget, cancellationToken).ConfigureAwait(false);

        var (trimmed, hasMore) = TrimProbeResult(requestedLimit, features);
        features = trimmed;

        var offset = Math.Max(0, query.Offset ?? 0);
        long exactMatchCount = features.Length;
        if (hasMore || offset > 0)
        {
            var countSql = RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query, attributeColumns);
            exactMatchCount = await _dataAccess.ExecuteCountAsync(mapping, countSql, _connectionTarget, cancellationToken).ConfigureAwait(false);
        }

        var totalCount = FeatureQueryPageTotals.ResolveReportedTotalCount(features.Length, hasMore, offset, exactMatchCount);
        return QueryResult<Feature>.Create(totalCount, features, hasMore);
    }

    public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        // The provider does not advertise native FlatGeobuf; return null so the server adapter
        // falls back to the in-process formatter.
        return Task.FromResult<byte[]?>(null);
    }

    public async Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var sql = RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteObjectIdsAsync(mapping, sql, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var sql = RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteCountAsync(mapping, sql, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
    {
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var sql = RedshiftFeatureQueryBuilder.BuildExtentQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteExtentAsync(mapping, sql, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var sql = RedshiftFeatureQueryBuilder.BuildStatistics(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteStatisticsAsync(mapping, sql, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId, string fieldName, TemporalPropertyType propertyType, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(GetTemporalExtentAsync), layerId);

    public async Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
    {
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);

        var emptyQuery = new FeatureQuery();
        var countSql = RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, emptyQuery, attributeColumns);
        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            var count = await _dataAccess.ExecuteCountAsync(mapping, countSql, _connectionTarget, cancellationToken).ConfigureAwait(false);
            return new EstimateResult
            {
                EstimatedCount = count,
                Extent = null
            };
        }

        var extentSql = RedshiftFeatureQueryBuilder.BuildExtentQuery(mapping, emptyQuery, attributeColumns);
        var countTask = _dataAccess.ExecuteCountAsync(mapping, countSql, _connectionTarget, cancellationToken);
        var extentTask = _dataAccess.ExecuteExtentAsync(mapping, extentSql, _connectionTarget, cancellationToken);
        await Task.WhenAll(countTask, extentTask).ConfigureAwait(false);

        return new EstimateResult
        {
            EstimatedCount = await countTask.ConfigureAwait(false),
            Extent = await extentTask.ConfigureAwait(false)
        };
    }

    public Task<QueryResult<Feature>> QueryTopFeaturesAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryTopFeaturesAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
        int layerId, FeatureQuery query, DateBinDefinition dateBin, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryDateBinsAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
        int layerId, FeatureQuery query, BinDefinition binDefinition, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryBinsAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
        int layerId, FeatureQuery query, H3AggregationQuery h3Query, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryH3Async), layerId);

    private async Task<(RedshiftLayerMapping Mapping, IReadOnlyList<string> AttributeColumns)> ResolveLayerAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var binding = _binding
            ?? throw new InvalidOperationException(
                "Redshift provider reads require a Metadata v2 provider binding; route requests through FeatureProviderQueryRouter.");
        if (binding.StorageLayerId != layerId)
        {
            throw new InvalidOperationException(
                $"Redshift provider binding targets storage layer {binding.StorageLayerId}, not requested layer {layerId}.");
        }

        // Every read path resolves its layer here, so this is the single seam that refuses a
        // read whose layer carries a read policy this provider cannot enforce (permanent
        // filter, row-level security predicate or field masks).
        await _readSecurity
            .EnsureNoUnenforcedPolicyAsync("Redshift", layerId, binding.Resource, rejectPermanentFilter: true, cancellationToken)
            .ConfigureAwait(false);

        var mapping = RedshiftLayerMapping.FromStorage(layerId, binding.StorageMapping);
        var attributeColumns = binding.Resource.SchemaFields
            .Where(f => f.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
                && !f.Name.Equals(mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Name)
            .ToArray();

        return (mapping, attributeColumns);
    }

    internal static (ImmutableArray<Feature> Features, bool HasMore) TrimProbeResult(
        int? requestedLimit,
        ImmutableArray<Feature> features)
    {
        if (requestedLimit is > 0 && features.Length > requestedLimit.Value)
        {
            return (features.RemoveAt(features.Length - 1), true);
        }

        return (features, false);
    }

    private static NotSupportedException NotSupported(string operation, int layerId)
        => new($"Redshift provider does not support '{operation}' for layer {layerId} in this slice.");
}
