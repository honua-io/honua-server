// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.Db.SqlServer.Queries.Filters;

namespace Honua.Db.SqlServer.Features.FeatureStore;

internal sealed partial class SqlServerFeatureStore : IFeatureDataProvider, IFeatureReader, IBindableFeatureDataProvider, IDistinctFeatureReader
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

    private readonly SqlServerFeatureDataAccess _dataAccess;
    private readonly FeatureProviderBinding? _binding;
    private readonly DataConnection? _boundConnection;
    private readonly IMetadataV2GraphProvider? _v2Provider;
    private readonly LayerReadSecurityResolver _readSecurity;
    private readonly IFilterExpressionService? _filterExpressions;

    public SqlServerFeatureStore(
        SqlServerFeatureDataAccess dataAccess,
        IMetadataV2GraphProvider? v2Provider,
        LayerReadSecurityResolver readSecurity,
        IFilterExpressionService? filterExpressions = null)
        : this(dataAccess, v2Provider, readSecurity, binding: null, filterExpressions)
    {
    }

    private SqlServerFeatureStore(
        SqlServerFeatureDataAccess dataAccess,
        IMetadataV2GraphProvider? v2Provider,
        LayerReadSecurityResolver readSecurity,
        FeatureProviderBinding? binding,
        IFilterExpressionService? filterExpressions)
    {
        _dataAccess = dataAccess ?? throw new ArgumentNullException(nameof(dataAccess));
        _v2Provider = v2Provider;
        _readSecurity = readSecurity ?? throw new ArgumentNullException(nameof(readSecurity));
        _filterExpressions = filterExpressions;
        _binding = binding;
        _boundConnection = binding?.Connection;
    }

    public string ProviderName => DataProviderNames.SqlServer;

    public FeatureProviderCapabilities Capabilities => _capabilities;

    public IFeatureReader Reader => this;

    public IFeatureWriter? Writer => null;

    public IFeatureWriter? CreateWriterForBinding(FeatureProviderBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var connection = binding.Connection;
        if (!_dataAccess.EditingEnabled || connection is not { IsActive: true, ConnectionStringEncrypted: null } ||
            connection.ConnectionId == Guid.Empty || connection.NormalizedProvider != DataProviderNames.SqlServer ||
            !string.Equals(connection.SecretType, "aws", StringComparison.OrdinalIgnoreCase) ||
            connection.SecretRef?.StartsWith("aws:secretsmanager:", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }
        return new BoundWriter(new SqlServerFeatureStore(_dataAccess, _v2Provider, _readSecurity, binding, _filterExpressions));
    }

    public IFeatureReader CreateReaderForBinding(FeatureProviderBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        return new SqlServerFeatureStore(_dataAccess, _v2Provider, _readSecurity, binding, _filterExpressions);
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

        query = PrepareQuery(query, mapping);
        var sql = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, attributeColumns);
        var features = await _dataAccess.ExecuteSelectAsync(mapping, sql, attributeColumns, _boundConnection, cancellationToken).ConfigureAwait(false);
        return features.Length == 0 ? null : features[0];
    }

    public async Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        ValidatePagination(query.Offset, query.Limit);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = PrepareQuery(query, mapping);

        // Probe one extra row when a Limit is requested so HasMoreResults is reported correctly
        // without paying for a separate COUNT query. The probe row is trimmed before returning.
        // Guard against int.MaxValue: requestedLimit.Value + 1 would overflow to int.MinValue and
        // emit a negative FETCH NEXT (mirrors MySqlFeatureStore.QueryPageAsync). At int.MaxValue
        // there can be no further page, so skip the probe and use the limit as-is.
        var requestedLimit = query.Limit;
        var probeQuery = requestedLimit.HasValue && requestedLimit.Value < int.MaxValue
            ? query with { Limit = requestedLimit.Value + 1 }
            : query;

        var sql = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, probeQuery, attributeColumns);
        var features = await _dataAccess.ExecuteSelectAsync(mapping, sql, attributeColumns, _boundConnection, cancellationToken).ConfigureAwait(false);

        var hasMore = false;
        if (requestedLimit.HasValue && features.Length > requestedLimit.Value)
        {
            hasMore = true;
            features = features.RemoveAt(features.Length - 1);
        }

        var offset = query.Offset ?? 0;
        // A nonempty last page proves the offset exists. An empty page can start past the end.
        long exactMatchCount = (long)offset + features.Length;
        if (hasMore || (offset > 0 && features.IsEmpty))
        {
            var countSql = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query, attributeColumns);
            exactMatchCount = await _dataAccess.ExecuteCountAsync(mapping, countSql, _boundConnection, cancellationToken).ConfigureAwait(false);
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
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        ValidatePagination(query.Offset, query.Limit);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = PrepareQuery(query, mapping);
        var sql = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteObjectIdsAsync(mapping, sql, _boundConnection, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = PrepareQuery(query, mapping);
        var sql = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteCountAsync(mapping, sql, _boundConnection, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
    {
        await EnsureReadPolicyEnforceableAsync(layerId, cancellationToken).ConfigureAwait(false);
        var (mapping, attributeColumns) = await ResolveLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        query = PrepareQuery(query ?? new FeatureQuery(), mapping);
        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            return null;
        }
        var sql = SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query, attributeColumns);
        return await _dataAccess.ExecuteExtentAsync(mapping, sql, _boundConnection, cancellationToken).ConfigureAwait(false);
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

        var emptyQuery = PrepareQuery(new FeatureQuery(), mapping);
        var countSql = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, emptyQuery, attributeColumns);
        var extentSql = string.IsNullOrWhiteSpace(mapping.GeometryColumn)
            ? null
            : SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, emptyQuery, attributeColumns);
        var countTask = _dataAccess.ExecuteCountAsync(mapping, countSql, _boundConnection, cancellationToken);
        var extentTask = extentSql == null
            ? Task.FromResult<FeatureExtent?>(null)
            : _dataAccess.ExecuteExtentAsync(mapping, extentSql, _boundConnection, cancellationToken);
        await Task.WhenAll(countTask, extentTask).ConfigureAwait(false);

        return new EstimateResult
        {
            EstimatedCount = await countTask.ConfigureAwait(false),
            Extent = await extentTask.ConfigureAwait(false)
        };
    }

    private async Task EnsureReadPolicyEnforceableAsync(int layerId, CancellationToken cancellationToken)
    {
        await EnsureCurrentPolicyAsync(layerId, cancellationToken).ConfigureAwait(false);
        await _readSecurity
            .EnsureNoUnenforcedPolicyAsync("SQL Server", layerId, _binding?.Resource, rejectPermanentFilter: false, cancellationToken)
            .ConfigureAwait(false);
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

    private async Task EnsureCurrentPolicyAsync(int layerId, CancellationToken cancellationToken)
    {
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
        if (!string.IsNullOrWhiteSpace(v2Filter?.Expression) &&
            (v2Filter.Expression != _binding?.Resource.PermanentFilter?.Expression ||
             v2Filter.Language != _binding?.Resource.PermanentFilter?.Language))
        {
            throw new NotSupportedException($"SQL Server permanent filter changed for layer {layerId}. A current binding is required.");
        }
    }

    private Task<(SqlServerLayerMapping Mapping, IReadOnlyList<string> AttributeColumns)> ResolveLayerAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var binding = _binding
            ?? throw new InvalidOperationException(
                "SQL Server provider reads require a Metadata v2 provider binding; route requests through FeatureProviderQueryRouter.");
        if (binding.StorageLayerId != layerId)
        {
            throw new InvalidOperationException(
                $"SQL Server provider binding targets storage layer {binding.StorageLayerId}, not requested layer {layerId}.");
        }

        var mapping = SqlServerLayerMapping.FromBinding(layerId, binding.StorageMapping, binding.Resource);
        var attributeColumns = binding.Resource.SchemaFields
            .Where(f => f.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
                && !f.Name.Equals(mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Name)
            .ToArray();

        return Task.FromResult<(SqlServerLayerMapping, IReadOnlyList<string>)>((mapping, attributeColumns));
    }

    private static void ValidatePagination(int? offset, int? limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset.GetValueOrDefault(), nameof(offset));
        ArgumentOutOfRangeException.ThrowIfNegative(limit.GetValueOrDefault(), nameof(limit));
    }

    private FeatureQuery PrepareQuery(FeatureQuery query, SqlServerLayerMapping mapping)
    {
        var resource = _binding!.Resource;
        var prepared = NonPostgresObjectIdConstraintNormalizer.Prepare(
            query, SqlServerFeatureQueryBuilder.ProviderLabel, mapping.PrimaryKeyColumn, _filterExpressions, resource);
        var predicate = PermanentFilterResolver.ParseSavedExpression(resource, _filterExpressions);
        if (prepared.EnforcedSqlFilter is { } enforced)
        {
            var source = enforced.SourceExpression ?? throw new NotSupportedException(
                "SQL Server requires the source expression for EnforcedSqlFilter.");
            predicate = And(predicate, source);
        }

        // Translate the complete caller expression alongside policy filters so they share
        // one parameter namespace. Leave opaque or supplemental SQL for the builder to reject.
        if (prepared.SqlFilter?.SourceExpression is { } caller &&
            string.IsNullOrWhiteSpace(prepared.Where) && !prepared.SqlFilterSupplementsWhere)
        {
            predicate = And(predicate, caller);
            prepared = prepared with { SqlFilter = null };
        }

        return predicate == null ? prepared : prepared with
        {
            EnforcedSqlFilter = new SqlServerFilterTranslator(mapping).Translate(predicate, resource)
        };

        static FilterExpression And(FilterExpression? left, FilterExpression right) =>
            left is null ? right : new BinaryExpression(left, BinaryOperator.And, right);
    }

    private static NotSupportedException NotSupported(string operation, int layerId)
        => new($"SQL Server provider does not support '{operation}' for layer {layerId} in this slice.");
}
