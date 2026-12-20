// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Oracle.Features.FeatureStore.Services;

namespace Honua.Db.Oracle.Features.FeatureStore;

internal sealed class OracleFeatureStore : IFeatureDataProvider, IFeatureReader, IBindableFeatureDataProvider, IDistinctFeatureReader
{
    private static readonly FeatureProviderCapabilities _capabilities = new()
    {
        SupportsQuery = true,
        SupportsCount = true,
        SupportsExtent = true,
        SupportsStatistics = false,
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

    private readonly OracleFeatureDataAccess _dataAccess;
    private readonly OracleSpatialGuard _spatialGuard;
    private readonly FeatureProviderBinding? _binding;
    private readonly OracleConnectionTarget _connectionTarget;
    private readonly IMetadataV2GraphProvider? _v2Provider;
    private readonly LayerReadSecurityResolver _readSecurity;
    private readonly IFilterExpressionService? _filterExpressions;

    public OracleFeatureStore(
        OracleFeatureDataAccess dataAccess,
        OracleSpatialGuard spatialGuard,
        IMetadataV2GraphProvider? v2Provider,
        LayerReadSecurityResolver readSecurity,
        IFilterExpressionService? filterExpressions = null)
        : this(dataAccess, spatialGuard, v2Provider, readSecurity, binding: null, filterExpressions)
    {
    }

    private OracleFeatureStore(
        OracleFeatureDataAccess dataAccess,
        OracleSpatialGuard spatialGuard,
        IMetadataV2GraphProvider? v2Provider,
        LayerReadSecurityResolver readSecurity,
        FeatureProviderBinding? binding,
        IFilterExpressionService? filterExpressions)
    {
        _dataAccess = dataAccess ?? throw new ArgumentNullException(nameof(dataAccess));
        _spatialGuard = spatialGuard ?? throw new ArgumentNullException(nameof(spatialGuard));
        _v2Provider = v2Provider;
        _readSecurity = readSecurity ?? throw new ArgumentNullException(nameof(readSecurity));
        _filterExpressions = filterExpressions;
        _binding = binding;
        _connectionTarget = new OracleConnectionTarget(binding?.Connection, binding?.StorageBinding.ConnectionId);
    }

    public string ProviderName => DataProviderNames.Oracle;

    public FeatureProviderCapabilities Capabilities => _capabilities;

    public IFeatureReader Reader => this;

    public IFeatureWriter? Writer => null;

    public IFeatureReader CreateReaderForBinding(FeatureProviderBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        return new OracleFeatureStore(_dataAccess, _spatialGuard, _v2Provider, _readSecurity, binding, _filterExpressions);
    }

    public async Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var query = new FeatureQuery
        {
            ObjectIds = [featureId],
            Limit = 1
        };

        var sql = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, attributeColumns);
        var features = await _dataAccess.ExecuteSelectAsync(mapping, sql, attributeColumns, _connectionTarget, cancellationToken).ConfigureAwait(false);
        return features.Length == 0 ? null : features[0];
    }

    public async Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = PrepareQuery(query, mapping.PrimaryKeyColumn);

        // Probe one extra row when a non-negative Limit is requested so HasMoreResults is reported
        // correctly without paying for a separate COUNT query. Guard negative limits (which would
        // evaluate 0 > -1 and crash in RemoveAt(-1)) and int.MaxValue (overflow to negative).
        var requestedLimit = query.Limit;
        var probeQuery = BuildProbeQuery(query);

        var sql = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, probeQuery, attributeColumns);
        var features = await _dataAccess.ExecuteSelectAsync(mapping, sql, attributeColumns, _connectionTarget, cancellationToken).ConfigureAwait(false);

        (features, var hasMore) = TrimProbeResult(requestedLimit, features);

        var offset = Math.Max(0, query.Offset ?? 0);
        long exactMatchCount = features.Length;
        if (hasMore || offset > 0)
        {
            var countSql = OracleFeatureQueryBuilder.BuildCountQuery(mapping, query, attributeColumns);
            exactMatchCount = await _dataAccess.ExecuteCountAsync(mapping, countSql, _connectionTarget, cancellationToken).ConfigureAwait(false);
        }

        var totalCount = FeatureQueryPageTotals.ResolveReportedTotalCount(features.Length, hasMore, offset, exactMatchCount);
        return QueryResult<Feature>.Create(totalCount, features, hasMore);
    }

    internal static FeatureQuery BuildProbeQuery(FeatureQuery query)
        => query.Limit is >= 0 and < int.MaxValue
            ? query with { Limit = query.Limit.Value + 1 }
            : query;

    internal static (ImmutableArray<Feature> Features, bool HasMore) TrimProbeResult(
        int? requestedLimit,
        ImmutableArray<Feature> features)
    {
        if (requestedLimit is >= 0 && features.Length > requestedLimit.Value)
        {
            return (features.RemoveAt(features.Length - 1), true);
        }

        return (features, false);
    }

    public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        // The provider does not advertise native FlatGeobuf; return null so the server adapter
        // falls back to the in-process formatter.
        return Task.FromResult<byte[]?>(null);
    }

    public async Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = PrepareQuery(query, mapping.PrimaryKeyColumn);
        var sql = OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteObjectIdsAsync(mapping, sql, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = PrepareQuery(query, mapping.PrimaryKeyColumn);
        var sql = OracleFeatureQueryBuilder.BuildCountQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteCountAsync(mapping, sql, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = query is { } extentQuery ? PrepareQuery(extentQuery, mapping.PrimaryKeyColumn) : null;
        var sql = OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteExtentAsync(mapping, sql, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryStatisticsAsync), layerId);

    public Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId, string fieldName, TemporalPropertyType propertyType, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(GetTemporalExtentAsync), layerId);

    public async Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);

        var emptyQuery = new FeatureQuery();
        var countSql = OracleFeatureQueryBuilder.BuildCountQuery(mapping, emptyQuery, attributeColumns);
        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            var count = await _dataAccess.ExecuteCountAsync(mapping, countSql, _connectionTarget, cancellationToken).ConfigureAwait(false);
            return new EstimateResult
            {
                EstimatedCount = count,
                Extent = null
            };
        }

        var extentSql = OracleFeatureQueryBuilder.BuildExtentQuery(mapping, emptyQuery, attributeColumns);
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

    private async Task EnsureReadPolicyEnforceableAsync(int layerId, CancellationToken cancellationToken)
    {
        await EnsureNoPermanentFilterAsync(layerId, cancellationToken).ConfigureAwait(false);
        await _readSecurity
            .EnsureNoUnenforcedPolicyAsync("Oracle", layerId, _binding?.Resource, rejectPermanentFilter: true, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task EnsureNoPermanentFilterAsync(int layerId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_binding?.Resource.PermanentFilter?.Expression))
        {
            throw CreateUnsupportedPermanentFilterException(layerId);
        }

        if (_v2Provider == null)
        {
            return;
        }
        var snapshot = await _v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.ResourcesByStorageLayerId.TryGetValue(layerId, out var resource))
        {
            return;
        }
        var v2Filter = resource.PermanentFilter;
        if (v2Filter != null && !string.IsNullOrWhiteSpace(v2Filter.Expression))
        {
            throw CreateUnsupportedPermanentFilterException(layerId);
        }
    }

    private static NotSupportedException CreateUnsupportedPermanentFilterException(int layerId)
        => new(
            $"Layer {layerId} has a permanent (row-visibility) filter configured, but the Oracle provider cannot enforce it: " +
            "the shared filter translator emits Postgres-flavored SQL that is not valid Oracle SQL. " +
            "Configure permanent filters only on Postgres layers, or remove the permanent filter from this layer.");

    private async Task<(OracleLayerMapping Mapping, IReadOnlyList<string> AttributeColumns)> ResolveLayerAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var binding = _binding
            ?? throw new InvalidOperationException(
                "Oracle provider reads require a Metadata v2 provider binding; route requests through FeatureProviderQueryRouter.");
        if (binding.StorageLayerId != layerId)
        {
            throw new InvalidOperationException(
                $"Oracle provider binding targets storage layer {binding.StorageLayerId}, not requested layer {layerId}.");
        }

        var mapping = OracleLayerMapping.FromStorage(layerId, binding.StorageMapping);

        // IP / clean-room enforcement: refuse non-SDO_GEOMETRY columns and enterprise geodatabase-versioned
        // tables before any read SQL runs. Result is cached per storage layer.
        await _spatialGuard.EnsureStandardSpatialAsync(mapping, _connectionTarget, cancellationToken).ConfigureAwait(false);

        var attributeColumns = binding.Resource.SchemaFields
            .Where(f => f.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
                && !f.Name.Equals(mapping.PrimaryKeyColumn, StringComparison.Ordinal))
            .Select(f => f.Name)
            .ToArray();

        return (mapping, attributeColumns);
    }

    private FeatureQuery PrepareQuery(FeatureQuery query, string primaryKeyColumn)
        => NonPostgresObjectIdConstraintNormalizer.Prepare(
            query,
            OracleFeatureQueryBuilder.ProviderLabel,
            primaryKeyColumn,
            _filterExpressions,
            _binding?.Resource);

    private static NotSupportedException NotSupported(string operation, int layerId)
        => new($"Oracle provider does not support '{operation}' for layer {layerId} in this slice.");
}
