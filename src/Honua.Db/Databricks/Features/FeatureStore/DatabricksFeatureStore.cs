// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;

namespace Honua.Db.Databricks.Features.FeatureStore;

internal sealed class DatabricksFeatureStore : IFeatureDataProvider, IFeatureReader, IBindableFeatureDataProvider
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
            SupportsNativeGml = false,
        },
    };

    private readonly DatabricksLayerMappingRegistry _mappings;
    private readonly IDatabricksFeatureDataAccess _dataAccess;
    private readonly LayerReadSecurityResolver _readSecurity;
    private readonly FeatureProviderBinding? _binding;
    private readonly DatabricksConnectionTarget _connectionTarget;

    public DatabricksFeatureStore(
        DatabricksLayerMappingRegistry mappings,
        IDatabricksFeatureDataAccess dataAccess,
        LayerReadSecurityResolver readSecurity)
        : this(mappings, dataAccess, readSecurity, binding: null)
    {
    }

    private DatabricksFeatureStore(
        DatabricksLayerMappingRegistry mappings,
        IDatabricksFeatureDataAccess dataAccess,
        LayerReadSecurityResolver readSecurity,
        FeatureProviderBinding? binding)
    {
        _mappings = mappings ?? throw new ArgumentNullException(nameof(mappings));
        _dataAccess = dataAccess ?? throw new ArgumentNullException(nameof(dataAccess));
        _readSecurity = readSecurity ?? throw new ArgumentNullException(nameof(readSecurity));
        _binding = binding;
        _connectionTarget = new DatabricksConnectionTarget(binding?.Connection, binding?.StorageBinding.ConnectionId);
    }

    public IFeatureReader CreateReaderForBinding(FeatureProviderBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return new DatabricksFeatureStore(_mappings, _dataAccess, _readSecurity, binding);
    }

    public string ProviderName => DataProviderNames.Databricks;

    public FeatureProviderCapabilities Capabilities => _capabilities;

    public IFeatureReader Reader => this;

    public IFeatureWriter? Writer => null;

    public async Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
    {
        var query = new FeatureQuery
        {
            ObjectIds = [featureId],
            Limit = 1,
        };
        var result = await QueryAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        return result.Items.Length == 0 ? null : result.Items[0];
    }

    public async Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var mapping = await ResolveMappingAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (query.Limit is <= 0)
        {
            var matched = await CountAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            var hasMoreRows = FeatureQueryPageTotals.HasMoreAfterPage(matched, query.Offset, 0);
            return QueryResult<Feature>.Create(matched, ImmutableArray<Feature>.Empty, hasMoreRows);
        }

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(mapping, query);
        var features = await _dataAccess.ExecuteSelectAsync(
            new DatabricksLayerQuery
            {
                Mapping = mapping,
                Statement = statement,
                DataConnection = _connectionTarget.Connection,
                RequiredConnectionId = _connectionTarget.RequiredConnectionId,
            },
            cancellationToken).ConfigureAwait(false);

        // When a non-empty page is smaller than the requested limit, the result is complete and
        // offset + page length is the total. When the page is full, or an empty page was returned
        // past offset > 0, issue a COUNT so numberMatched / totalCount is never fabricated.
        var offset = Math.Max(0, query.Offset ?? 0);
        long totalCount;
        var hasMore = false;
        if ((query.Limit is int limit && limit > 0 && features.Length >= limit)
            || (features.Length == 0 && offset > 0))
        {
            totalCount = await CountAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            hasMore = FeatureQueryPageTotals.HasMoreAfterPage(totalCount, query.Offset, features.Length);
        }
        else
        {
            totalCount = (long)offset + features.Length;
        }

        return QueryResult<Feature>.Create(totalCount, features, hasMore);
    }

    public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => Task.FromResult<byte[]?>(null);

    public async Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var mapping = await ResolveMappingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var statement = DatabricksFeatureQueryBuilder.BuildObjectIds(mapping, query);
        return string.IsNullOrWhiteSpace(_connectionTarget.RequiredConnectionId)
            ? await _dataAccess.ExecuteObjectIdsAsync(statement, cancellationToken, _connectionTarget.Connection).ConfigureAwait(false)
            : await _dataAccess.ExecuteObjectIdsAsync(statement, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var mapping = await ResolveMappingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var statement = DatabricksFeatureQueryBuilder.BuildCount(mapping, query);
        return string.IsNullOrWhiteSpace(_connectionTarget.RequiredConnectionId)
            ? await _dataAccess.ExecuteCountAsync(statement, cancellationToken, _connectionTarget.Connection).ConfigureAwait(false)
            : await _dataAccess.ExecuteCountAsync(statement, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
    {
        var mapping = await ResolveMappingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var statement = DatabricksFeatureQueryBuilder.BuildExtent(mapping, query);
        return await _dataAccess.ExecuteExtentAsync(
            new DatabricksLayerQuery
            {
                Mapping = mapping,
                Statement = statement,
                DataConnection = _connectionTarget.Connection,
                RequiredConnectionId = _connectionTarget.RequiredConnectionId,
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
    {
        var countTask = CountAsync(layerId, default, cancellationToken);
        var extentTask = GetExtentAsync(layerId, null, cancellationToken);
        await Task.WhenAll(countTask, extentTask).ConfigureAwait(false);

        return new EstimateResult
        {
            EstimatedCount = await countTask.ConfigureAwait(false),
            Extent = await extentTask.ConfigureAwait(false),
        };
    }

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var mapping = await ResolveMappingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var statement = DatabricksFeatureQueryBuilder.BuildStatistics(mapping, query);
        return string.IsNullOrWhiteSpace(_connectionTarget.RequiredConnectionId)
            ? await _dataAccess.ExecuteStatisticsAsync(statement, cancellationToken, _connectionTarget.Connection).ConfigureAwait(false)
            : await _dataAccess.ExecuteStatisticsAsync(statement, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    public Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId, string fieldName, TemporalPropertyType propertyType, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(GetTemporalExtentAsync), layerId);

    public Task<QueryResult<Feature>> QueryTopFeaturesAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryTopFeaturesAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
        int layerId, FeatureQuery query, DateBinDefinition dateBin, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryDateBinsAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
        int layerId, FeatureQuery query, BinDefinition binDefinition, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryBinsAsync), layerId);

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
        int layerId, FeatureQuery query, H3AggregationQuery h3Query, CancellationToken cancellationToken = default)
    {
        var mapping = await ResolveMappingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var statement = DatabricksFeatureQueryBuilder.BuildH3Aggregation(mapping, query, h3Query);
        return string.IsNullOrWhiteSpace(_connectionTarget.RequiredConnectionId)
            ? await _dataAccess.ExecuteStatisticsAsync(statement, cancellationToken, _connectionTarget.Connection).ConfigureAwait(false)
            : await _dataAccess.ExecuteStatisticsAsync(statement, _connectionTarget, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DatabricksLayerMapping> ResolveMappingAsync(int layerId, CancellationToken cancellationToken)
    {
        await _readSecurity
            .EnsureNoUnenforcedPolicyAsync("Databricks", layerId, _binding?.Resource, rejectPermanentFilter: true, cancellationToken)
            .ConfigureAwait(false);

        return _mappings.Resolve(layerId, _binding);
    }

    private static NotSupportedException NotSupported(string operation, int layerId)
        => new($"Databricks provider does not support '{operation}' for layer {layerId} in this slice.");
}
