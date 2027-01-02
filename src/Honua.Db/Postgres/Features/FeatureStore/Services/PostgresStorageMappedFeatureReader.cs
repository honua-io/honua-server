// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader : IFeatureReader, IDistinctFeatureReader, IPagedFeatureReader, IStreamingFeatureStore, ICountedFeatureStreamReader, IObjectIdStreamingReader, IFeatureExtentCountReader
{
    private const string UnsupportedWhereClauseMessage =
        "WHERE clause format not supported for source-backed PostGIS layers.";
    private const int MaxJsonbBuildObjectPairs = 50;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly PostgresBoundConnectionProvider? _boundConnectionProvider;
    private readonly ObjectPool<Dictionary<string, object?>> _dictionaryPool;
    private readonly MetadataV2Object _resource;
    private readonly ImmutableArray<string>? _jsonFields;
    private readonly string[] _decimalFields;
    private readonly FeatureStorageMapping _mapping;
    private readonly DataConnection? _connection;
    private readonly IConnectionEncryptionService? _connectionEncryptionService;
    private readonly IRequestSecretReferenceResolver? _secretReferenceResolver;
    private readonly IResolvedConnectionStringValidator? _resolvedConnectionStringValidator;
    private readonly IFilterExpressionService? _filterExpressionService;
    private readonly LayerReadSecurityResolver _readSecurity;
    private readonly ILogger _logger;
    private readonly CachedPlanHealContext _planHealContext;
    private readonly string _qualifiedTableName;
    private readonly string? _managedFeatureSchema;
    private readonly bool? _preferSerialBoundedSpatialReads;
    private readonly bool _disableJitForSourceSpatialCounts;
    private readonly bool? _preferSerialSourceSpatialCounts;
    private readonly string _primaryKeyColumn;
    private readonly string _primaryIdFieldName;
    private readonly string _encodedPrimaryIdName;
    private readonly bool _injectObjectId;
    private readonly string? _documentStorePrimaryIdName;
    private readonly string? _geometryColumn;
    private readonly int _storageSrid;
    // A layer is served in the SRID it advertises, which may differ from its table's SRID.
    private readonly int _advertisedSrid;
    private readonly string? _layerDiscriminatorColumn;
    private readonly int? _layerDiscriminatorValue;
    private string? _resolvedBoundConnectionString;

    internal IRuntimeTunableAdmissionGate? AdmissionGate { get; init; }
    internal bool ForceCustomPlanForPointViewports { get; init; }

    internal bool ReuseTableTotals { get; init; } = true;

    bool IRasterPointBatchReader.SupportsImplicitPrimaryKeyOrder => _mapping.IsSourceBacked;

    internal MetadataV2Layer? NamedLayer { get; init; }

    public PostgresStorageMappedFeatureReader(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ObjectPool<Dictionary<string, object?>> dictionaryPool,
        MetadataV2Object resource,
        FeatureStorageMapping mapping,
        DataConnection? connection,
        IConnectionEncryptionService? connectionEncryptionService,
        LayerReadSecurityResolver readSecurity,
        ILogger? logger = null,
        IFilterExpressionService? filterExpressionService = null,
        string? managedFeatureSchema = null,
        PostgresBoundConnectionProvider? boundConnectionProvider = null,
        bool? preferSerialBoundedSpatialReads = null,
        bool disableJitForSourceSpatialCounts = false,
        bool? preferSerialSourceSpatialCounts = null,
        IRequestSecretReferenceResolver? secretReferenceResolver = null,
        IResolvedConnectionStringValidator? resolvedConnectionStringValidator = null)
    {
        _secretReferenceResolver = secretReferenceResolver;
        _resolvedConnectionStringValidator = resolvedConnectionStringValidator;
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _dictionaryPool = dictionaryPool ?? throw new ArgumentNullException(nameof(dictionaryPool));
        _resource = resource ?? throw new ArgumentNullException(nameof(resource));
        _jsonFields = FeatureQuery.JsonFieldsOf(_resource.SchemaFields);
        _decimalFields = ExactDecimalAttributes.FieldNames(_resource.SchemaFields);
        _mapping = mapping ?? throw new ArgumentNullException(nameof(mapping));
        _managedFeatureSchema = string.IsNullOrWhiteSpace(managedFeatureSchema) ? null : managedFeatureSchema.Trim();
        _preferSerialBoundedSpatialReads = preferSerialBoundedSpatialReads;
        _disableJitForSourceSpatialCounts = disableJitForSourceSpatialCounts;
        _preferSerialSourceSpatialCounts = preferSerialSourceSpatialCounts;
        _connection = connection;
        _boundConnectionProvider = boundConnectionProvider;
        _connectionEncryptionService = connectionEncryptionService;
        _filterExpressionService = filterExpressionService;
        // Without a named layer the read depends on the layers that publish the resource, so the resolver must hold
        // the graph.
        _readSecurity = readSecurity ?? throw new ArgumentNullException(nameof(readSecurity));
        _logger = logger ?? NullLogger.Instance;
        _planHealContext = new CachedPlanHealContext(StatementCache: null, _logger);
        _compiledSqlQuery = _mapping.SqlQuery is { } sqlQuery
            ? SqlQueryTemplateCompiler.Compile(sqlQuery)
            : null;
        _qualifiedTableName = _compiledSqlQuery is not null
            ? ValidateAndQuoteIdentifier(FeatureStorageMapping.LogicalSqlQueryTableName)
            : QuoteQualifiedTableName(_mapping);
        _primaryKeyColumn = ValidateAndQuoteIdentifier(_mapping.PrimaryKeyColumn);
        (_primaryIdFieldName, _injectObjectId, _encodedPrimaryIdName) = ResolvePrimaryIdNames();
        _documentStorePrimaryIdName = ResolveDocumentStorePrimaryIdField()?.Name;
        _geometryColumn = string.IsNullOrWhiteSpace(_mapping.GeometryColumn)
            ? null
            : ValidateAndQuoteIdentifier(_mapping.GeometryColumn!);
        _storageSrid = _mapping.StorageSrid ?? _resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        _advertisedSrid = _resource.ReadSrid() ?? _storageSrid;
        // When the binding declares a layer-discriminator column (rows for many layers
        // share one physical table, e.g. the shared 'features' table keyed by 'layer_id'),
        // capture the column and the bound layer's id so every read is constrained to this
        // layer's rows. Without it, a query for one layer would leak features of other
        // layers stored in the same table.
        _layerDiscriminatorColumn = string.IsNullOrWhiteSpace(_mapping.LayerDiscriminatorColumn)
            ? null
            : ValidateAndQuoteIdentifier(_mapping.LayerDiscriminatorColumn!);
        _layerDiscriminatorValue = _mapping.LayerDiscriminatorValue;
    }

    private (string PrimaryId, bool InjectObjectId, string EncodedPrimaryId) ResolvePrimaryIdNames()
    {
        // On a source table a semantic public ID remains a source attribute. In the managed store
        // the public ID is the physical key under its published name.
        var primaryIdFieldName = ResolveDocumentStorePrimaryIdField()?.Name
            ?? _resource.SchemaFields.FirstOrDefault(field =>
                field.Name.Equals(_mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase))?.Name
            ?? _mapping.PrimaryKeyColumn;
        var objectIdField = _resource.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase));
        var injectObjectId = objectIdField is null || objectIdField.Name.Equals(primaryIdFieldName, StringComparison.OrdinalIgnoreCase);
        // Encode the primary key as objectid unless a source attribute owns that name.
        var encodedPrimaryIdName = injectObjectId ? FieldNames.ObjectId : primaryIdFieldName;
        return (primaryIdFieldName, injectObjectId, encodedPrimaryIdName);
    }

    private MetadataV2Field? ResolveDocumentStorePrimaryIdField()
        => _mapping.StoresAttributesAsDocument ? _resource.FindDeclaredIntegerPrimaryIdField() : null;

    public async Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
    {
        var query = new FeatureQuery
        {
            ObjectIds = ImmutableArray.Create(featureId),
            Limit = 1
        };

        if (await SupportsManagedWritesAsync(layerId, cancellationToken).ConfigureAwait(false))
        {
            query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
            return await ReadManagedSnapshotAsync(query, cancellationToken).ConfigureAwait(false);
        }

        var result = await QueryPageAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        return result.Items.Length == 0 ? null : result.Items[0];
    }

    public async Task<QueryResult<Feature>> QueryAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        if (query.IncludeReadStateToken
            && !query.Distinct
            && await SupportsManagedWritesAsync(layerId, cancellationToken).ConfigureAwait(false))
        {
            return await QueryManagedSnapshotsAsync(query, cancellationToken).ConfigureAwait(false);
        }

        if (!query.IncludeReadStateToken
            || query.ExcludeAttributes
            || query.EnforcedMaskedFields is not { IsDefaultOrEmpty: false } maskedFields)
        {
            return await QueryCoreAsync(query, cancellationToken).ConfigureAwait(false);
        }

        var unmasked = query with { EnforcedMaskedFields = ImmutableArray<string>.Empty };
        var result = await QueryCoreAsync(unmasked, cancellationToken).ConfigureAwait(false);
        return PostgresFeatureStoreRefactored.MaskQueryResultWithStateTokens(result, maskedFields);
    }

    // A page cut short of the nearest count reads one probe row so the more-results flag is exact.
    private async Task<QueryResult<Feature>> QueryNearestNeighborsAsync(
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var paging = query.NearestNeighborCountExceedsLimit()
            ? FeatureReadPagingMode.ProbeNextPage
            : FeatureReadPagingMode.Exact;
        var options = new FeatureReadOpenOptions(paging, FeatureReadPlanMode.AllowSerial);
        var page = await ReadBufferedPageAsync(query, options, cancellationToken).ConfigureAwait(false);
        return QueryResult<Feature>.Create(page.Items.Length, page.Items, page.HasMoreResults);
    }

    // Only public entry points resolve security. Nested count/page operations use
    // this same resolved query, including when no row filter or field mask applies.
    private async Task<QueryResult<Feature>> QueryCoreAsync(
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        if (IsNearestNeighborQuery(query))
        {
            return await QueryNearestNeighborsAsync(query, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if ((CanReadUnfilteredPageWithTotal(query, connection) || CanReadFirstPageWithTotal(query, connection)) &&
            await TryReadPageWithTotalAsync(query, connection, cancellationToken).ConfigureAwait(false) is { } counted)
        {
            return counted;
        }

        return !query.Distinct && query.Offset.GetValueOrDefault() == 0 && query.Limit is > 0
            ? await ReadFirstPageThenCountAsync(connection, query, cancellationToken).ConfigureAwait(false)
            : await ReadCountThenPageAsync(connection, query, cancellationToken).ConfigureAwait(false);
    }

    private async Task<QueryResult<Feature>> ReadFirstPageThenCountAsync(
        NpgsqlConnectionLease connection,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var items = await ExecuteFeatureQueryAsync(query, cancellationToken, connection).ConfigureAwait(false);
        if (items.Length < query.Limit)
        {
            return QueryResult<Feature>.Create(items.Length, items, hasMoreResults: false);
        }

        // READ COMMITTED permits deletes between the page and count snapshots.
        // Never report fewer matches than the rows this response already contains.
        var options = new CountExecutionOptions(CountScope.AssociatedFeatureRead, cancellationToken);
        var total = await ExecuteCountOnConnectionAsync(connection, query, options).ConfigureAwait(false);
        return QueryResult<Feature>.Create(Math.Max(total, items.Length), items, total > items.Length);
    }

    public async Task<byte[]?> QueryFlatGeobufAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        return await QueryFlatGeobufAsyncCore(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ImmutableArray<long>> QueryObjectIdsAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        var objectIds = await StreamObjectIdsAsync(layerId, query, cancellationToken).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        // ToArrayAsync gives this caller sole ownership. No mutable reference escapes.
        return ImmutableCollectionsMarshal.AsImmutableArray(objectIds);
    }

    public async IAsyncEnumerable<long> StreamObjectIdsAsync(
        int layerId,
        FeatureQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        var sql = new SqlBuilder();
        var objectIdExpression = query.ReturnPublicObjectIds && !string.IsNullOrWhiteSpace(query.PublicIdAttributeName)
            ? ResolveColumnExpression(query.PublicIdAttributeName, sql)
            : _primaryKeyColumn;
        var selectedId = ReadsNearestRowsByIndex(query) ? NearestObjectIdColumn : objectIdExpression;
        sql.Append(CultureInfo.InvariantCulture, $"SELECT {selectedId}::bigint");
        AppendFilteredSource(sql, query, () => [_primaryKeyColumn, $"{objectIdExpression} AS {NearestObjectIdColumn}"]);
        AppendOrderBy(sql, query);
        AppendPagination(sql, query);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_objectids") with
        {
            Behavior = CommandBehavior.SingleResult
        };
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return ReadKey(reader);
        }
    }

    public async Task<long> CountAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        return await CountCoreAsync(query, isAssociatedFeatureRead: false, cancellationToken).ConfigureAwait(false);
    }

    private SqlBuilder AppendCount(SqlBuilder sql, FeatureQuery query)
    {
        if (!query.Distinct)
        {
            AppendFilteredCount(sql, query);
            if (sql.ReadsTableTotal)
            {
                AppendTotalBasis(sql);
            }

            return sql;
        }

        // Match the distinct select: attribute parameters are bound before the source,
        // and DISTINCT compares the text form of the jsonb projection.
        var attributesSelect = $"{BuildAttributesJsonbExpression(query, sql)}::text";
        sql.Append(CultureInfo.InvariantCulture,
            $"SELECT COUNT(*)::bigint FROM (SELECT DISTINCT {attributesSelect} AS attributes FROM {BuildFeatureSource(query, sql)}");
        AppendFilter(sql, query);
        sql.Append(CultureInfo.InvariantCulture, ") AS distinct_values");
        return sql;
    }

    private async Task<long> CountCoreAsync(
        FeatureQuery query, bool isAssociatedFeatureRead, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var scope = isAssociatedFeatureRead ? CountScope.AssociatedFeatureRead : CountScope.Standalone;
        return await ExecuteCountOnConnectionAsync(
            connection,
            query,
            new CountExecutionOptions(scope, cancellationToken)).ConfigureAwait(false);
    }

    public async Task<FeatureExtent?> GetExtentAsync(
        int layerId,
        FeatureQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        if (_geometryColumn == null)
        {
            return null;
        }

        var effectiveQuery = await ApplyReadSecurityAsync(
            query ?? new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        var result = await ReadSpatialEstimatesAsync(effectiveQuery, SpatialEstimate.Extent, cancellationToken).ConfigureAwait(false);
        return result.Extent;
    }

    private enum SpatialEstimate
    {
        Extent,
        CountAndExtent,
    }

    private async Task<EstimateResult> ReadSpatialEstimatesAsync(
        FeatureQuery query, SpatialEstimate estimate, CancellationToken cancellationToken)
    {
        var includeCount = estimate == SpatialEstimate.CountAndExtent;
        var geometryExpression = BuildGeometryExpression(query);
        var sql = new SqlBuilder();
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT ST_XMin(extent), ST_YMin(extent), ST_XMax(extent), ST_YMax(extent){(includeCount ? ", row_count" : "")}
            FROM (
                SELECT ST_Extent({geometryExpression}) AS extent{(includeCount ? ", COUNT(*) AS row_count" : "")}
                FROM {BuildFeatureSource(query, sql)}
            """);
        AppendFilter(sql, query);
        // ST_Extent skips null geometries. Filtering them here would evaluate the guard twice.
        sql.Append(CultureInfo.InvariantCulture, ") AS extent_query");

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = CreateCachedPlanReadRequest(connection, sql, includeCount ? "storage_mapped_estimates" : "storage_mapped_extent");
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return default;
        }

        return new EstimateResult
        {
            EstimatedCount = includeCount ? reader.GetInt64(4) : 0,
            Extent = reader.IsDBNull(0) ? null : FeatureExtent.Create(
                reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3),
                query.OutputSrid ?? _advertisedSrid)
        };
    }

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!query.OutStatistics.HasValue || query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            throw new ArgumentException("OutStatistics must be specified for a statistics query.", nameof(query));
        }

        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        return await ExecuteStatisticsQueryAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId,
        string fieldName,
        TemporalPropertyType propertyType,
        CancellationToken cancellationToken = default)
    {
        var query = await ApplyReadSecurityAsync(new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        if (query.EnforcedMaskedFields is { IsDefaultOrEmpty: false } masked &&
            masked.Contains(fieldName, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }
        var fieldType = propertyType switch
        {
            TemporalPropertyType.Date => MetadataV2FieldType.Date,
            TemporalPropertyType.DateTime => MetadataV2FieldType.DateTime,
            _ => throw new ArgumentOutOfRangeException(nameof(propertyType))
        };
        var sql = new SqlBuilder();
        var field = ResolveColumnExpression(fieldName, sql);
        var minimum = BuildStatisticsAggregateExpression(StatisticType.Min, field, fieldType);
        var maximum = BuildStatisticsAggregateExpression(StatisticType.Max, field, fieldType);
        sql.Append(CultureInfo.InvariantCulture, $"SELECT {minimum}, {maximum} FROM {BuildFeatureSource(query, sql)}");
        AppendFilter(sql, query);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_temporal_extent");
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var start = FeatureDataAccess.ReadTemporalValue(reader, 0);
        var end = FeatureDataAccess.ReadTemporalValue(reader, 1);
        return start is null && end is null ? null : TemporalExtentResult.Create(start, end);
    }

    public Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
        => ReadExtentAndCountAsync(new FeatureQuery(), cancellationToken);

    public async Task<(FeatureExtent? Extent, long Count)?> TryGetExtentAndCountAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        // DISTINCT counts projected attribute sets. COUNT(*) counts rows.
        if (query.Distinct)
        {
            return null;
        }

        var result = await ReadExtentAndCountAsync(query, cancellationToken).ConfigureAwait(false);
        return (result.Extent, result.EstimatedCount);
    }

    private async Task<EstimateResult> ReadExtentAndCountAsync(FeatureQuery query, CancellationToken cancellationToken)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        if (_geometryColumn == null)
        {
            return new EstimateResult
            {
                EstimatedCount = await CountCoreAsync(query, isAssociatedFeatureRead: false, cancellationToken).ConfigureAwait(false)
            };
        }

        return await ReadSpatialEstimatesAsync(query, SpatialEstimate.CountAndExtent, cancellationToken).ConfigureAwait(false);
    }

    public bool SupportsTopFeatures => false;

    public Task<QueryResult<Feature>> QueryTopFeaturesAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Top-feature queries are not supported for source-backed PostGIS layers yet.");

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
        int layerId,
        FeatureQuery query,
        BinDefinition binDefinition,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Bins are not supported for source-backed PostGIS layers yet.");

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
        int layerId,
        FeatureQuery query,
        H3AggregationQuery h3Query,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("H3 queries are not supported for source-backed PostGIS layers yet.");

    bool IPagedFeatureReader.PrefersExactFirstPage(FeatureQuery query) =>
        _mapping.IsSourceBacked && _resource.ReadGeometryType() == MetadataV2GeometryType.Point &&
        query.Offset.GetValueOrDefault() == 0 && query.Limit is > 0 and <= MaxBoundedSpatialPlanLimit &&
        !query.Distinct && !query.IncludeReadStateToken && query.StatementBudget is null &&
        HasOnlySpatialPredicate(query) && HasDefaultPlannerOrder(query) &&
        (query.SpatialFilter is null || CanUseBoundedSpatialPlan(query));

    // Source GetAsync reads a full page. Managed writes need a separate concurrency snapshot.
    public bool ReturnsStorageSnapshots(FeatureQuery query)
        => !HasManagedFeatureMapping && query == new FeatureQuery
        {
            Limit = 1,
            SqlFilter = query.SqlFilter,
            JsonFields = query.JsonFields,
            GeometryType = query.GeometryType,
            SpatialReferenceSrid = query.SpatialReferenceSrid,
            PublicIdAttributeName = query.PublicIdAttributeName
        };

    public async Task<PagedQueryResult<Feature>> QueryPageAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        if (!query.Limit.HasValue || query.Limit.Value == int.MaxValue)
        {
            var result = await QueryCoreAsync(query, cancellationToken).ConfigureAwait(false);
            return PagedQueryResult<Feature>.Create(result.Items, result.HasMoreResults, result.TotalCount);
        }

        var options = new FeatureReadOpenOptions(FeatureReadPagingMode.ProbeNextPage, FeatureReadPlanMode.AllowSerial);
        return await ReadBufferedPageAsync(query, options, cancellationToken).ConfigureAwait(false);
    }

    public IAsyncEnumerable<Feature> StreamFeaturesAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default) =>
        StreamCoreAsync(query, null, cancellationToken);

    private async IAsyncEnumerable<Feature> StreamCoreAsync(
        FeatureQuery query,
        NpgsqlConnectionLease? countedConnection,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (countedConnection is null)
        {
            query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        }

        await using var budget = await OpenBudgetedConnectionAsync(query, cancellationToken).ConfigureAwait(false);
        var (readQuery, paging) = ResolveStreamPaging(query, countedConnection);
        await using var session = await OpenFeatureReadSessionAsync(readQuery,
            new FeatureReadOpenOptions(paging, FeatureReadPlanMode.Default, countedConnection ?? budget?.Lease),
            cancellationToken).ConfigureAwait(false);
        var reader = session.Reader!;
        var rowContext = CreateRowContext(session);
        var countedRowsRead = 0;
        try
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var isProbe = countedConnection is not null && countedRowsRead++ == query.Limit;
                yield return isProbe
                    ? ReadFeature(reader, rowContext)
                    : ReadStreamedFeature(session, rowContext);
            }

            await session.DisposeQueryAsync().ConfigureAwait(false);
            if (budget is not null)
            {
                await budget.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ReportOmittedGeometries(session.OmittedGeometryCount, query);
        }
    }

    private static (FeatureQuery Query, FeatureReadPagingMode Paging) ResolveStreamPaging(
        FeatureQuery query, NpgsqlConnectionLease? countedConnection)
    {
        if (countedConnection is null)
        {
            return (query, FeatureReadPagingMode.Exact);
        }

        // Keep the ordinary offset stream's limit-plus-one plan when the probe fits.
        // At the page bound add the probe in SQL so geometry still shares its bounds.
        return query.Offset is > 0 && query.Limit < MaxBoundedSpatialPlanLimit
            ? (query with { Limit = query.Limit + 1 }, FeatureReadPagingMode.Exact)
            : (query, FeatureReadPagingMode.ProbeNextPage);
    }

    private Feature ReadStreamedFeature(FeatureReadSession session, MappedFeatureRowContext context)
    {
        var row = ReadFeatureRow(session.Reader!, context);
        if (row.GeometryOmitted)
        {
            session.OmittedGeometryCount++;
        }

        return row.Feature;
    }

    public async IAsyncEnumerable<IReadOnlyList<Feature>> StreamFeatureBatchesAsync(
        int layerId,
        FeatureQuery query,
        int batchSize = 1000,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var batch = new List<Feature>(Math.Max(1, batchSize));
        await foreach (var feature in StreamFeaturesAsync(layerId, query, cancellationToken)
                           .WithCancellation(cancellationToken))
        {
            batch.Add(feature);
            if (batch.Count >= batchSize)
            {
                yield return batch.ToArray();
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            yield return batch.ToArray();
        }
    }

    public IAsyncEnumerable<GmlFeature> StreamGmlFeaturesAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("GML streaming is not supported for source-backed PostGIS layers yet.");

    private async Task<ImmutableArray<Feature>> ExecuteFeatureQueryAsync(
        FeatureQuery query,
        CancellationToken cancellationToken,
        NpgsqlConnectionLease? borrowedConnection = null)
    {
        await using var session = await OpenFeatureReadSessionAsync(
            query,
            new FeatureReadOpenOptions(
                FeatureReadPagingMode.Exact,
                FeatureReadPlanMode.AllowSerial,
                BorrowedConnection: borrowedConnection),
            cancellationToken).ConfigureAwait(false);
        using var rows = await ReadFeatureRowsAsync(session, maxServedRows: null, cancellationToken).ConfigureAwait(false);
        ReportOmittedGeometries(session.OmittedGeometryCount, query);
        return rows.ToImmutable(rows.Count);
    }

    private async Task<PooledFeatureBuffer> ReadFeatureRowsAsync(
        FeatureReadSession session,
        int? maxServedRows,
        CancellationToken cancellationToken)
    {
        var rows = new PooledFeatureBuffer();
        var omittedGeometryCount = 0L;
        try
        {
            var reader = session.Reader!;
            var rowContext = CreateRowContext(session);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (rows.Count == maxServedRows)
                {
                    // Preserve key validation. The extra row only signals that another page exists.
                    _ = ReadKey(reader);
                    session.HasProbeRow = true;
                    continue;
                }

                ReadMatchedTotal(session, reader);
                var row = ReadFeatureRow(reader, rowContext);
                if (row.GeometryOmitted)
                {
                    omittedGeometryCount++;
                }

                rows.Add(row.Feature);
            }

            session.OmittedGeometryCount = omittedGeometryCount;
            return rows;
        }
        catch
        {
            rows.Dispose();
            throw;
        }
    }

    private SqlBuilder BuildFeatureSelect(FeatureQuery query, bool probeLimit)
        => BuildFeatureSelectCore(query, (FeatureSelectProjection.Default, probeLimit), TryGetSmallintComparison(query));

    private SqlBuilder BuildFeatureSelectCore(
        FeatureQuery query, (FeatureSelectProjection Projection, bool ProbeLimit) selection, SmallintComparison? comparison)
        => AppendFeatureSelect(CreateFeatureSelectBuilder(selection, comparison), query, selection);

    private SqlBuilder AppendFeatureSelect(
        SqlBuilder sql, FeatureQuery query, (FeatureSelectProjection Projection, bool ProbeLimit) selection)
    {
        var (projection, probeLimit) = selection;
        if (probeLimit && projection is FeatureSelectProjection.Default or FeatureSelectProjection.Json)
        {
            GuardOffsetProbeProjection(sql, query);
        }

        AppendFeatureProjection(sql, query, projection);
        if (query.Distinct)
        {
            AppendPagination(sql, query, probeLimit);
        }
        else if (projection != FeatureSelectProjection.ManagedSnapshot
            && (query.Limit.HasValue || query.Offset.HasValue || IsNearestNeighborQuery(query)))
        {
            AppendPagedFeatureSource(sql, query, probeLimit);
        }
        else
        {
            AppendFilteredSource(sql, query, () =>
                [.. BuildPageColumns(sql, query).Columns, ValidateAndQuoteIdentifier(_mapping.AttributesColumn!)]);
            AppendOrderBy(sql, query);
            if (projection == FeatureSelectProjection.ManagedSnapshot)
            {
                AppendPagination(sql, query, probeLimit);
            }
        }
        return sql;
    }

    private string BuildGeometrySelect(FeatureQuery query, FeatureSelectProjection projection)
    {
        // Preserve Z/M ordinates through extended WKB when the canonical query requests it (returnZ/
        // returnM); ST_AsBinary emits 2D OGC WKB and silently drops higher ordinates. EWKB is read
        // transparently by the WKB consumers, so 2D-only data is unaffected.
        var geometryEncoder = query.IncludeZ || query.IncludeM ? "ST_AsEWKB" : "ST_AsBinary";
        var readGeometry = !query.ExcludeGeometry || query.IncludeReadStateToken;
        return !readGeometry || _geometryColumn == null
            ? "NULL::bytea"
            : FiniteGeometrySql.CoalesceOmittedSentinel(
                _geometryColumn,
                $"{geometryEncoder}({BuildSelectedGeometryExpression(query, projection)})",
                FiniteGeometrySql.OmittedByteaSentinel);
    }

    private void AppendFeatureProjection(SqlBuilder sql, FeatureQuery query, FeatureSelectProjection projection)
    {
        var geometrySelect = BuildGeometrySelect(query, projection);
        if (query.Distinct)
        {
            sql.Append(CultureInfo.InvariantCulture, "SELECT objectid, geometry, attributes FROM (SELECT DISTINCT 0::bigint AS objectid, NULL AS geometry, ");
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture, "SELECT ").Append(_primaryKeyColumn).Append("::bigint AS objectid,\n       ")
                .Append(sql.ForServedRows(geometrySelect)).Append(" AS geometry,\n       ");
        }

        AppendAttributesProjection(sql, query, projection);
        var distanceSelect = BuildDistanceSelectExpression(query, sql);
        if (query.Distinct)
        {
            // DISTINCT compares and orders the text representation.
            sql.Append(CultureInfo.InvariantCulture, $"::text AS attributes FROM {BuildFeatureSource(query, sql)}");
            AppendFilter(sql, query);
            sql.Append(CultureInfo.InvariantCulture, ") AS distinct_values");
            AppendDistinctOrderBy(sql, query);
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture, " AS attributes");
            if (sql.ProjectsMatchedTotal)
            {
                AppendMatchedTotal(sql, query);
            }
            sql.Append(CultureInfo.InvariantCulture, distanceSelect);
            AppendNativeAttributeSelect(sql);
            sql.Append(CultureInfo.InvariantCulture, BuildReadStateProjection(projection));
        }
    }

    private void AppendAttributesProjection(SqlBuilder sql, FeatureQuery query, FeatureSelectProjection projection)
    {
        if (sql.ServedRowCondition is { } condition)
        {
            sql.Append(CultureInfo.InvariantCulture, $"CASE WHEN {condition} THEN ");
        }

        if (projection == FeatureSelectProjection.Json || !TryAppendNativeAttributesProjection(query, sql))
        {
            sql.Append(CultureInfo.InvariantCulture, BuildAttributesJsonbExpression(query, sql));
        }

        if (sql.ServedRowCondition is not null)
        {
            sql.Append(CultureInfo.InvariantCulture, " END");
        }
    }

    private static SqlBuilder CreateFeatureSelectBuilder(
        (FeatureSelectProjection Projection, bool ProbeLimit) selection, SmallintComparison? comparison)
        => new()
        {
            SmallintComparison = comparison,
            ProbesNextPage = selection.ProbeLimit,
            ProjectsMatchedTotal = selection.Projection == FeatureSelectProjection.PageWithTotal,
            IsFeaturePage = selection.Projection is FeatureSelectProjection.Default or FeatureSelectProjection.PageWithTotal or
                FeatureSelectProjection.RasterGeometry or FeatureSelectProjection.RasterPoints
        };

    private string BuildGeometryExpression(FeatureQuery query)
        => BuildGeometryExpression(query, FiniteGeometrySql.IsFinite);

    private string BuildGeometryExpression(FeatureQuery query, Func<string, string> isFinite)
        => TryBuildGeometryGuardParts(query, new(isFinite)) is { } parts
            ? FiniteGeometrySql.NullUnless(parts.Condition, parts.Expression)
            : "NULL";

    private string BuildAttributesJsonbExpression(FeatureQuery query, SqlBuilder sql)
    {
        if (query.ExcludeAttributes)
        {
            return "NULL::jsonb";
        }

        var fields = GetStatementAttributeFields(sql, query);
        if (fields.Length == 0)
        {
            return "'{}'::jsonb";
        }

        return BuildAttributesJsonbExpression(
            fields,
            useMapping: true,
            sql.AddParameter,
            query.Distinct || !string.IsNullOrWhiteSpace(_mapping.AttributesColumn) ? _primaryKeyColumn : null);
    }

    private string BuildAttributesJsonbExpression(
        MetadataV2Field[] fields,
        bool useMapping,
        Func<object?, string> addParameter,
        string? distinctObjectIdExpression = null)
        => BuildAttributesJsonbExpression(
            fields,
            useMapping ? _mapping.AttributesColumn : null,
            addParameter,
            distinctObjectIdExpression);

    private string BuildAttributesJsonbExpression(
        MetadataV2Field[] fields,
        string? attributesColumn,
        Func<object?, string> addParameter,
        string? distinctObjectIdExpression = null)
    {
        var chunks = fields
            .Chunk(MaxJsonbBuildObjectPairs)
            .Select(chunk => BuildAttributesExpressionChunk(
                chunk,
                attributesColumn,
                addParameter,
                distinctObjectIdExpression));

        return $"({string.Join(" || ", chunks)})";
    }

    private string BuildAttributesExpressionChunk(
        IEnumerable<MetadataV2Field> fields,
        string? attributesColumn,
        Func<object?, string> addParameter,
        string? distinctObjectIdExpression = null)
    {
        var parts = new List<string>();
        var jsonbAccessor = string.IsNullOrWhiteSpace(attributesColumn)
            ? null
            : ValidateAndQuoteIdentifier(attributesColumn);
        foreach (var field in fields)
        {
            var keyExpression = $"{addParameter(field.Name)}::text";
            parts.Add(keyExpression);
            // When the resource declares an attributes JSONB column (a single column holding
            // the per-field values), pull the field from that column instead of expecting a
            // column-per-field on the table — the seed-driven test fixture's shared 'features'
            // table follows that shape, and v1 catalog readers used the same projection before
            // the cutover.
            //
            // Use the jsonb-preserving accessor (->) for numeric/boolean/json fields so the
            // value round-trips with its declared type (an integer field returns a JSON
            // number, not a string). Text-like types keep the text accessor (->>) so existing
            // string formatting is unchanged. DateTime values may also be epoch numbers.
            if (distinctObjectIdExpression is not null &&
                field.Name.Equals(_primaryIdFieldName, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(distinctObjectIdExpression);
            }
            else if (jsonbAccessor is not null)
            {
                var accessor = PreservesJsonType(field.Type) ? "->" : "->>";
                parts.Add($"{jsonbAccessor} {accessor} {keyExpression}");
            }
            else
            {
                parts.Add(ColumnValueExpression(field));
            }
        }

        return $"jsonb_build_object({string.Join(", ", parts)})";
    }

    // An exact decimal leaves as its canonical text so jsonb never rounds it through a number.
    // timestamptz already serialises as RFC 3339 text inside jsonb, so it keeps the column.
    private static string ColumnValueExpression(MetadataV2Field field)
    {
        var column = QuoteSourceColumn(field);
        return field.Type == MetadataV2FieldType.Decimal ? $"{column}::text" : column;
    }

    private static bool IsObjectIdField(string fieldName)
        => fieldName.Equals("objectid", StringComparison.OrdinalIgnoreCase)
            || fieldName.Equals("object_id", StringComparison.OrdinalIgnoreCase);

    private static bool PreservesJsonType(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double
            or MetadataV2FieldType.Float
            or MetadataV2FieldType.Boolean
            or MetadataV2FieldType.DateTime
            or MetadataV2FieldType.Json;

    private MetadataV2Field[] GetStatementAttributeFields(SqlBuilder sql, FeatureQuery query)
        => sql.AttributeFields ??= ResolveAttributeFields(query);

    private static bool MapsToSourceColumn(MetadataV2Field field)
        => string.IsNullOrWhiteSpace(field.Expression);

    private MetadataV2Field[] ResolveAttributeFields(FeatureQuery query)
    {
        if (query.OutFields is { IsDefault: false, IsEmpty: true })
        {
            return [];
        }

        var maskedFields = query.EnforcedMaskedFields is { IsDefaultOrEmpty: false } fields
            ? fields.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        // A field mapped to its own column only needs a column name QuoteSourceColumn can
        // emit. When the resource declares an attributes JSONB column the name is used
        // solely as a JSON key and an escaped string literal, so requiring
        // identifier safety there silently dropped legitimate field names from
        // every protocol's projection. STAC extension properties are the concrete
        // case: `eo:cloud_cover` is a declared, filterable queryable, yet it was
        // absent from FeatureServer/OGC API Features/STAC responses because the
        // colon failed the identifier check. The JSONB branch is not
        // ungated, though: it keeps the jsonb-key allow-list (which admits the prefixed
        // shapes but no quote, whitespace or control character), so nothing that could
        // break out of the escaped string literal reaches the emitted SQL either way.
        var readsPhysicalColumns = string.IsNullOrWhiteSpace(_mapping.AttributesColumn);
        var declaredFields = _resource.SchemaFields
             .Where(field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
                 && (readsPhysicalColumns
                     ? MapsToSourceColumn(field) && SqlIdentifier.IsQuotableIdentifier(SourceColumnOf(field))
                     : FeatureQueryBuilder.IsValidJsonAttributeKey(field.Name))
                && maskedFields?.Contains(field.Name) != true)
            .ToArray();

        if (!query.OutFields.HasValue || query.OutFields.Value.IsDefault)
        {
            return declaredFields;
        }

        var requested = query.OutFields.Value.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return declaredFields
            .Where(field => requested.Contains(field.Name))
            .ToArray();
    }

    private void AppendFilter(SqlBuilder sql, FeatureQuery query, string prefix = "WHERE")
        => AppendConditions(sql, BuildFilterConditions(sql, query), prefix);

    private List<string> BuildFilterConditions(SqlBuilder sql, FeatureQuery query)
    {
        var conditions = new List<string>();
        if (sql.SmallintComparison is { } smallint)
        {
            conditions.Add(BuildSmallintTypeGuard(smallint, lockRelation: false));
        }
        if (query.TextSearch is { } search)
        {
            conditions.Add(FeatureTextSearchSql.Build(search,
                field => ResolveColumnExpression(field, sql),
                text => sql.AddParameter(text),
                (column, value) => $"STRPOS({column}, {value})"));
        }

        // Constrain shared-table reads to the bound layer's rows. The discriminator
        // (e.g. 'layer_id' on the shared 'features' table) is applied to every read path
        // because they all build the same filter conditions, preventing cross-layer leakage.
        if (_layerDiscriminatorColumn is not null && _layerDiscriminatorValue is int discriminator)
        {
            conditions.Add($"{_layerDiscriminatorColumn} = {sql.AddParameter(discriminator)}");
        }

        if (query.EnforcedSqlFilter != null)
        {
            conditions.Add(ConvertSqlFilter(query.EnforcedSqlFilter, sql, ColumnLookupOrder.DeclarationOrder));
        }

        if (query.SqlFilter != null)
        {
            conditions.Add(sql.SmallintComparison is { } comparison
                ? $"{ResolveColumnExpression(comparison.FieldName, sql)} {comparison.Operator} {sql.AddParameter(comparison.Value)}"
                : ConvertSqlFilter(query.SqlFilter, sql));
        }
        else if (!string.IsNullOrWhiteSpace(query.Where))
        {
            conditions.Add(ParseWhereClause(query.Where!, sql));
        }

        if (query.ObjectIds.HasValue && !query.ObjectIds.Value.IsDefaultOrEmpty)
        {
            conditions.Add($"{_primaryKeyColumn} = ANY({sql.AddParameter(query.ObjectIds.Value.ToArray())})");
        }

        if (query.AfterFeatureId is { } afterFeatureId)
        {
            conditions.Add($"{_primaryKeyColumn} > {sql.AddParameter(afterFeatureId)}");
        }

        if (query.SpatialFilter.HasValue && _geometryColumn != null)
        {
            conditions.Add(BuildSpatialFilter(query, sql));
        }

        if (query.TemporalFilter.HasValue)
        {
            conditions.Add(BuildTemporalFilter(query.TemporalFilter.Value, sql));
        }

        return conditions;
    }

    private static void AppendConditions(SqlBuilder sql, List<string> conditions, string prefix)
    {
        if (conditions.Count == 0)
        {
            return;
        }

        sql.HasOuterFilter = true;
        sql.Append(CultureInfo.InvariantCulture, $" {prefix} ");
        sql.Append(
            CultureInfo.InvariantCulture,
            string.Join(" AND ", conditions.Select(static condition => $"({condition})")));
    }

    // Resolution and validation live in the shared LayerReadSecurityResolver (resource-keyed
    // overload) so this reader enforces exactly what the layer-id keyed feature store does.
    private async Task<FeatureQuery> ApplyReadSecurityAsync(
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        await ValidateManagedPartitionAsync(cancellationToken).ConfigureAwait(false);
        await ValidateVersionedReadAsync(query, cancellationToken).ConfigureAwait(false);

        using var layerScope = LayerDefinitionFilterScope.PushUnlessNamed(_resource, NamedLayer);
        var target = await _readSecurity.ResolveTargetAsync(_resource, cancellationToken).ConfigureAwait(false);
        if (query.EnforcedSqlFilter is null &&
            _filterExpressionService is null &&
            target.PermanentFilters().Any())
        {
            throw new InvalidOperationException(
                $"Permanent filter enforcement is unavailable for source-backed resource '{_resource.Metadata.Id}'.");
        }

        return RememberDriftHiddenFields(
            await _readSecurity.ApplyAsync(target, query, cancellationToken).ConfigureAwait(false));
    }

    // OGC API Features `datetime` (and any temporal query) lands here as a
    // TemporalFilter. Row interval is [start, COALESCE(end, start)];
    // it must intersect the query interval [Start, End].
    private string BuildTemporalFilter(TemporalFilter filter, SqlBuilder sql)
    {
        var columnType = TemporalColumnType(filter);
        var startColumn = ResolveTemporalFilterColumn(filter.PropertyName, columnType, sql);
        var hasEndProperty = !string.IsNullOrWhiteSpace(filter.EndPropertyName);
        var rowEnd = hasEndProperty
            ? $"COALESCE({ResolveTemporalFilterColumn(filter.EndPropertyName!, columnType, sql)}, {startColumn})"
            : startColumn;

        var reachesStart = filter.Start is { } start
            ? $"{rowEnd} >= {sql.AddParameter(TemporalBound(start, columnType))}"
            : null;
        var startsBeforeEnd = filter.End is { } end
            ? $"{startColumn} <= {sql.AddParameter(TemporalBound(end, columnType))}"
            : null;
        if (reachesStart is null && startsBeforeEnd is null)
        {
            return "TRUE";
        }

        var predicate = reachesStart is not null && startsBeforeEnd is not null
            ? $"{reachesStart} AND {startsBeforeEnd}"
            : reachesStart ?? startsBeforeEnd!;
        return FeatureQueryBuilder.WithUndatedRows(filter, predicate, new(startColumn, reachesStart));
    }

    private TemporalPropertyType TemporalColumnType(TemporalFilter filter)
        => TryResolveFieldType(filter.PropertyName) switch
        {
            MetadataV2FieldType.Date => TemporalPropertyType.Date,
            MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => TemporalPropertyType.DateTime,
            _ => filter.PropertyType,
        };

    // A date column holds whole days, so an instant selects the day it falls on.
    private static object TemporalBound(DateTimeOffset instant, TemporalPropertyType type)
        => type == TemporalPropertyType.Date
            ? DateOnly.FromDateTime(instant.UtcDateTime)
            : instant.UtcDateTime;

    private string ResolveTemporalFilterColumn(string propertyName, TemporalPropertyType type, SqlBuilder sql)
    {
        var column = ResolveColumnExpression(propertyName, sql);
        if (IsNativeTemporalColumn(propertyName, column))
        {
            return column;
        }

        var timestamp = WrapEpochAwareTimestamp(column);
        return type == TemporalPropertyType.Date ? $"({timestamp})::date" : timestamp;
    }

    private bool IsNativeTemporalColumn(string propertyName, string columnExpression)
    {
        if (!string.IsNullOrWhiteSpace(_mapping.AttributesColumn) &&
            columnExpression.Contains("->>", StringComparison.Ordinal))
        {
            return false;
        }

        var field = _resource.SchemaFields.FirstOrDefault(candidate =>
            candidate.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase));
        return field?.Type is MetadataV2FieldType.DateTime
            or MetadataV2FieldType.TimestampOffset
            or MetadataV2FieldType.Date;
    }

    // The same date attribute can be persisted as an ISO-8601 string (seeded rows)
    // or as epoch-milliseconds rendered as text (GSR applyEdits). A bare
    // `::timestamptz` cast on epoch-ms text raises SQLSTATE 22008. Detect the
    // numeric form and convert via to_timestamp; otherwise cast the ISO text.
    private static string WrapEpochAwareTimestamp(string textExpression)
    {
        // Physical source columns can already be timestamp/date typed. Converting to text
        // before empty/epoch detection keeps that path type-correct while retaining support
        // for JSONB epoch-millisecond values.
        var trimmed = $"NULLIF(({textExpression})::text, '')";
        return $"CASE WHEN {trimmed} ~ '^-?[0-9]+$' " +
               $"THEN to_timestamp({trimmed}::double precision / 1000.0) " +
               $"ELSE {trimmed}::timestamptz END";
    }

    private static string BuildWhereJoiner(SqlBuilder sql)
        => sql.HasOuterFilter ? "AND" : "WHERE";

    private async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsQueryAsync(
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var sql = new SqlBuilder();
        var groupByExpressions = new List<string>();
        var selectParts = new List<string>();

        if (query.GroupByFields.HasValue && !query.GroupByFields.Value.IsDefaultOrEmpty)
        {
            foreach (var groupByField in query.GroupByFields.Value)
            {
                var groupByExpression = ResolveGroupKeyExpression(groupByField, sql);
                selectParts.Add($"{groupByExpression} AS {ValidateAndQuoteIdentifier(groupByField)}");
                groupByExpressions.Add(groupByExpression);
            }
        }

        AddOutStatistics(selectParts, query.OutStatistics!.Value, sql);

        sql.Append(CultureInfo.InvariantCulture, $"SELECT {string.Join(", ", selectParts)} FROM {BuildFeatureSource(query, sql)}");
        AppendFilter(sql, query);

        if (groupByExpressions.Count > 0)
        {
            sql.Append(CultureInfo.InvariantCulture, $" GROUP BY {string.Join(", ", groupByExpressions)}");
        }

        AppendStatisticsHaving(sql, query);
        AppendStatisticsOrderBy(sql, query);
        AppendPagination(sql, query);

        return await ReadStatisticsRowsAsync(sql, cancellationToken).ConfigureAwait(false);
    }

    // A JSONB accessor yields text: group and return numeric keys by their declared type so
    // 2 sorts before 10, 1 and 1.0 share a group, and the value matches the advertised field type.
    // A stored value that is not a number groups with NULL.
    private string ResolveGroupKeyExpression(string fieldName, SqlBuilder sql)
    {
        var column = ResolveColumnExpression(fieldName, sql);
        if (!IsJsonNumericField(fieldName))
        {
            return column;
        }

        // Decimal keys stay text: the statistics reader would turn a numeric key into a double and merge distinct values.
        return TryResolveFieldType(fieldName) switch
        {
            MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => $"({BuildLenientNumericExpression(column)})::bigint",
            MetadataV2FieldType.Double or MetadataV2FieldType.Float => $"({BuildLenientNumericExpression(column)})::double precision",
            _ => column,
        };
    }

    // Stored JSONB values of a numeric field can be "1.0", "" or text that is not a number at
    // all. Read the numeric ones as numbers and the rest as NULL rather than failing the query.
    private static string BuildLenientNumericExpression(string valueExpression)
    {
        var text = $"btrim(({valueExpression})::text)";
        return $"(CASE WHEN {text} ~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]+)?$' THEN {text}::numeric END)";
    }

    private void AddOutStatistics(List<string> selectParts, ImmutableArray<StatisticDefinition> statistics, SqlBuilder sql)
    {
        foreach (var statistic in statistics)
        {
            var field = ResolveFieldDefinition(statistic.OnStatisticField);
            var fieldExpression = ResolveColumnExpression(statistic.OnStatisticField, sql);
            var aggregateExpression = BuildStatisticsAggregateExpression(
                statistic.StatisticType,
                fieldExpression,
                field.Type);
            selectParts.Add($"{aggregateExpression} AS {ValidateAndQuoteIdentifier(statistic.OutStatisticFieldName)}");
        }
    }

    private async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ReadStatisticsRowsAsync(
        SqlBuilder sql,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_statistics");
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;

        var rows = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>();
        string[]? fieldNames = null;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            fieldNames ??= Enumerable.Range(0, reader.FieldCount)
                .Select(reader.GetName)
                .ToArray();
            var row = new Dictionary<string, object?>(fieldNames.Length, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < fieldNames.Length; i++)
            {
                row[fieldNames[i]] = reader.IsDBNull(i)
                    ? null
                    : StatisticsValueConverter.Convert(reader.GetValue(i));
            }

            rows.Add(row);
        }

        return rows.ToImmutable();
    }

    internal static string BuildStatisticsAggregateExpression(
        StatisticType statisticType,
        string fieldExpression,
        MetadataV2FieldType fieldType)
    {
        var numericExpression = FeatureQueryBuilder.IsFractionalFieldType(fieldType)
            ? FeatureQueryBuilder.BuildFiniteNumericExpression($"NULLIF(({fieldExpression})::text, '')")
            : BuildNullableNumericExpression(fieldExpression);
        var orderedExpression = IsNumericFieldType(fieldType)
            ? numericExpression
            : IsTemporalFieldType(fieldType)
                ? FeatureQueryBuilder.BuildEpochAwareTemporalExpression(fieldExpression, fieldType)
                : fieldExpression;
        var aggregate = statisticType switch
        {
            StatisticType.Count => IsNumericFieldType(fieldType)
                ? $"COUNT({numericExpression})"
                : $"COUNT({fieldExpression})",
            StatisticType.Sum => $"SUM({numericExpression})",
            StatisticType.Min => $"MIN({orderedExpression})",
            StatisticType.Max => $"MAX({orderedExpression})",
            StatisticType.Avg => $"AVG({numericExpression})",
            StatisticType.Stddev => $"STDDEV_SAMP({numericExpression})",
            StatisticType.Var => $"VAR_SAMP({numericExpression})",
            _ => throw new ArgumentOutOfRangeException(nameof(statisticType), statisticType, "Unsupported statistic type")
        };
        return FeatureQueryBuilder.AsStatisticsResult(aggregate, statisticType, fieldType);
    }

    private static string BuildNullableNumericExpression(string fieldExpression)
        => $"NULLIF(({fieldExpression})::text, '')::numeric";

    private static bool IsNumericFieldType(MetadataV2FieldType fieldType)
        => fieldType is MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double
            or MetadataV2FieldType.Float
            or MetadataV2FieldType.Decimal;

    private static bool IsTemporalFieldType(MetadataV2FieldType fieldType)
        => fieldType is MetadataV2FieldType.DateTime
            or MetadataV2FieldType.TimestampOffset
            or MetadataV2FieldType.Date
            or MetadataV2FieldType.Time;

    private void AppendStatisticsHaving(SqlBuilder sql, FeatureQuery query)
    {
        if (query.Having is not { IsDefaultOrEmpty: false } conditions)
        {
            return;
        }

        var clauses = new List<string>(conditions.Length);
        foreach (var condition in conditions)
        {
            var field = ResolveFieldDefinition(condition.OnStatisticField);
            var fieldExpression = ResolveColumnExpression(condition.OnStatisticField, sql);
            var aggregate = BuildStatisticsAggregateExpression(
                condition.StatisticType,
                fieldExpression,
                condition.FieldType ?? field.Type);
            clauses.Add($"{aggregate} {condition.Operator.ToSql()} {sql.AddParameter(condition.BoundValue())}");
        }

        sql.Append(CultureInfo.InvariantCulture, $" HAVING {string.Join(" AND ", clauses)}");
    }

    private static void AppendDefaultStatisticsOrderBy(SqlBuilder sql, FeatureQuery query)
    {
        if (RelationalFeatureStoreHelpers.RequiresPrimaryKeyPageOrder(query)
            && query.GroupByFields is { IsDefaultOrEmpty: false } defaultGroups)
        {
            // Order by the group columns' output positions (see below) so JSONB keys
            // reuse the exact grouped expression without binding duplicate parameters.
            var positions = Enumerable.Range(1, defaultGroups.Length)
                .Select(static position => $"{position.ToString(CultureInfo.InvariantCulture)} ASC");
            sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", positions)}");
        }
    }

    private void AppendStatisticsOrderBy(SqlBuilder sql, FeatureQuery query)
    {
        if (query.OrderBy is not { IsDefaultOrEmpty: false } orderBy)
        {
            AppendDefaultStatisticsOrderBy(sql, query);
            return;
        }

        var statistics = query.OutStatistics.GetValueOrDefault();
        var groupByFields = query.GroupByFields.GetValueOrDefault();
        var expressions = new List<string>(orderBy.Length);
        var unorderedGroupPositions = Enumerable.Range(1, groupByFields.IsDefault ? 0 : groupByFields.Length).ToList();
        foreach (var clause in orderBy)
        {
            string expression;
            var statistic = statistics.FirstOrDefault(candidate =>
                candidate.OutStatisticFieldName.Equals(clause.Field, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(statistic.OnStatisticField))
            {
                var field = ResolveFieldDefinition(statistic.OnStatisticField);
                expression = BuildStatisticsAggregateExpression(
                    statistic.StatisticType,
                    ResolveColumnExpression(statistic.OnStatisticField, sql),
                    statistic.FieldType ?? field.Type);
            }
            else
            {
                var groupField = groupByFields.FirstOrDefault(field =>
                    field.Equals(clause.Field, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(groupField))
                {
                    throw new ArgumentException($"Statistics ORDER BY field '{clause.Field}' was not declared.");
                }

                // Group fields lead the SELECT list. Order by that output position so a
                // JSONB key reuses the exact grouped expression: resolving it again binds
                // a new parameter, which PostgreSQL treats as a different expression and
                // rejects with 42803 even when both parameter values name the same key.
                var groupPosition = groupByFields.IndexOf(groupField) + 1;
                unorderedGroupPositions.Remove(groupPosition);
                expression = groupPosition.ToString(CultureInfo.InvariantCulture);
            }

            expressions.Add($"{expression} {(clause.Ascending ? "ASC" : "DESC")}{FeatureQueryBuilder.GetNullOrderingSuffix(clause.NullOrdering)}");
        }

        if (RelationalFeatureStoreHelpers.IsPaged(query))
        {
            expressions.AddRange(unorderedGroupPositions
                .Select(static position => $"{position.ToString(CultureInfo.InvariantCulture)} ASC"));
        }

        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", expressions)}");
    }

    private enum ColumnLookupOrder
    {
        PublishedFirst,
        DeclarationOrder
    }

    private string ConvertSqlFilter(
        SqlFragment sqlFilter,
        SqlBuilder sql,
        ColumnLookupOrder lookupOrder = ColumnLookupOrder.PublishedFirst)
    {
        // Join filters bind their key values as strings. Cast only operands of
        // declared JSON numeric fields, leaving text predicates and values intact.
        var typedSql = JsonNumericParameterPredicateRegex().Replace(sqlFilter.Sql, match =>
        {
            var fieldName = match.Groups["identifier"].Value.Replace("\"\"", "\"", StringComparison.Ordinal);
            return IsJsonNumericField(fieldName)
                ? match.Groups["prefix"].Value + SqlFilterParameterRegex().Replace(
                    match.Groups["operand"].Value, parameter => parameter.Value + "::numeric")
                : match.Value;
        });
        var converted = SqlFilterParameterRegex().Replace(
            typedSql,
            match =>
            {
                var index = int.Parse(match.Groups["index"].Value, CultureInfo.InvariantCulture);
                if ((uint)index >= (uint)sqlFilter.Parameters.Count)
                {
                    throw new ArgumentException(UnsupportedWhereClauseMessage);
                }

                return sql.AddParameter(sqlFilter.Parameters[index]);
            });

        return ResolveFieldReferences(converted, sql, lookupOrder);
    }

    // Accessors and quoted identifiers both name fields. A column the accessor pass emits waits
    // behind a placeholder, so the identifier pass never reads it again as a field name.
    private string ResolveFieldReferences(
        string filterSql,
        SqlBuilder sql,
        ColumnLookupOrder lookupOrder = ColumnLookupOrder.PublishedFirst)
    {
        if (filterSql.AsSpan().IndexOfAny('\u0001', '\u0002') >= 0)
        {
            throw new ArgumentException(UnsupportedWhereClauseMessage);
        }

        var resolvedColumns = new List<string>();
        var withPlaceholders = RewriteAttributeTextAccessExpressions(
            filterSql,
            fieldName =>
            {
                resolvedColumns.Add(ResolveColumnExpression(fieldName, sql, lookupOrder));
                return string.Create(CultureInfo.InvariantCulture, $"\u0001{resolvedColumns.Count - 1}\u0002");
            },
            TryResolveFieldType,
            usePhysicalNumericColumns: string.IsNullOrWhiteSpace(_mapping.AttributesColumn));
        var resolved = QuotedIdentifierRegex().Replace(
            withPlaceholders, match => ResolveQuotedIdentifier(withPlaceholders, match, (sql, lookupOrder)));
        return ResolvedColumnPlaceholderRegex().Replace(
            resolved, match => resolvedColumns[int.Parse(match.Groups["index"].Value, CultureInfo.InvariantCulture)]);
    }

    // A JSON operator after the document column reads the document itself, not a field named like it.
    private string ResolveQuotedIdentifier(
        string filterSql,
        Match match,
        (SqlBuilder Sql, ColumnLookupOrder LookupOrder) target)
    {
        var identifier = match.Groups["identifier"].Value.Replace("\"\"", "\"", StringComparison.Ordinal);
        var following = filterSql.AsSpan(match.Index + match.Length).TrimStart();
        return identifier.Equals(_mapping.AttributesColumn, StringComparison.OrdinalIgnoreCase)
            && (following.StartsWith("->", StringComparison.Ordinal) || following.StartsWith("#>", StringComparison.Ordinal))
            ? ValidateAndQuoteIdentifier(identifier)
            : ResolveWhereColumnExpression(identifier, target.Sql, target.LookupOrder);
    }

    internal static string RewriteAttributeTextAccessExpressions(
        string sql,
        Func<string, string> resolveColumnExpression,
        Func<string, MetadataV2FieldType?>? resolveFieldType = null,
        bool usePhysicalNumericColumns = false)
    {
        if (usePhysicalNumericColumns && resolveFieldType is not null)
        {
            // Canonical JSONB filters cast text to the declared numeric type. A mapped
            // physical column needs no text round trip, which prevents ordinary source
            // indexes from satisfying selective predicates. Retain the numeric cast:
            // native numeric/decimal fields are also published as Double, and their
            // declared floating-point semantics must survive. PostgreSQL eliminates
            // identity casts on columns already having the target type. Match the
            // complete canonical cast, leaving text operations and intentional casts
            // to a different type unchanged. JSONB mappings still need their coercion.
            sql = NumericAttributeCastRegex().Replace(sql, match =>
            {
                var fieldName = match.Groups["field"].Value.Replace("''", "'", StringComparison.Ordinal);
                var expectedCast = resolveFieldType(fieldName) switch
                {
                    MetadataV2FieldType.Integer => "integer",
                    MetadataV2FieldType.BigInteger => "bigint",
                    // Same cast GetJsonCastType emits for Float: numeric literals are bound
                    // as double precision, so a physical column must drop the JSONB text
                    // round trip at that precision rather than the legacy real cast.
                    MetadataV2FieldType.Float => "double precision",
                    MetadataV2FieldType.Double => "double precision",
                    _ => null
                };
                return string.Equals(match.Groups["cast"].Value, expectedCast, StringComparison.OrdinalIgnoreCase)
                    ? $"({resolveColumnExpression(fieldName)})::{expectedCast}"
                    : match.Value;
            });
        }

        if (usePhysicalNumericColumns)
        {
            sql = RewritePhysicalJsonAccessExpressions(sql, resolveColumnExpression);
        }

        return RewriteTextAccessMatches(sql, resolveColumnExpression, resolveFieldType);
    }

    private static string RewriteTextAccessMatches(
        string sql,
        Func<string, string> resolveColumnExpression,
        Func<string, MetadataV2FieldType?>? resolveFieldType)
        => AttributeTextAccessRegex().Replace(
            sql,
            match =>
            {
                var fieldName = match.Groups["field"].Value.Replace("''", "'", StringComparison.Ordinal);
                var column = $"({resolveColumnExpression(fieldName)})::text";

                // The translator emits `attributes ->> 'field'` text accessors for filter
                // operands. For numeric/temporal/boolean/uuid fields the empty-string-to-NULL
                // coercion is required so a downstream `::numeric`/`::timestamptz` cast does
                // not choke on empty text (and so the GSR "empty numeric == null" semantics
                // hold). For text/string fields it must NOT be applied: GSR and PostgreSQL
                // treat an empty string as a non-NULL value, so wrapping a string column in
                // NULLIF(..., '') would make `field IS NOT NULL` (and `field = ''`) silently
                // drop empty-string rows, diverging from the source service.
                var fieldType = resolveFieldType?.Invoke(fieldName);
                return PreservesEmptyString(fieldType) ? column : $"NULLIF({column}, '')";
            });

    private static string RewritePhysicalJsonAccessExpressions(
        string sql,
        Func<string, string> resolveColumnExpression)
        => AttributeJsonAccessRegex().Replace(
            sql,
            match =>
            {
                var fieldName = match.Groups["field"].Value.Replace("''", "'", StringComparison.Ordinal);
                return $"({resolveColumnExpression(fieldName)})::jsonb";
            });

    // String-like fields whose empty-string values must survive filter translation as a
    // non-NULL value. Null (unresolved) field type keeps the legacy NULLIF behavior so the
    // change is scoped to fields whose type is known to be textual.
    private static bool PreservesEmptyString(MetadataV2FieldType? fieldType)
        => fieldType is MetadataV2FieldType.String or MetadataV2FieldType.Uuid;

    private MetadataV2FieldType? TryResolveFieldType(string fieldName)
    {
        var field = _resource.SchemaFields.FirstOrDefault(candidate =>
            candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        return field?.Type ?? (IsObjectIdField(fieldName) ? MetadataV2FieldType.BigInteger : null);
    }

    private string BuildSpatialFilter(FeatureQuery query, SqlBuilder sql)
    {
        var geometryColumn = $"{_geometryColumn}::geometry";
        if (query.SpatialFilter!.Value.SpatialRelationship == SpatialRelationship.NearestNeighbor)
        {
            return $"{geometryColumn} IS NOT NULL";
        }

        // Keep the same intersection predicate for counts and rows. Even an
        // extra OR branch can change which geometries GiST filters out.
        var predicate = TryBuildPointEnvelopeFilter(query, sql, geometryColumn)
            ?? BuildSpatialRelationshipPredicate(query, sql, geometryColumn);
        if (!query.IncludeNullGeometry)
        {
            return predicate;
        }

        if (query.VersionContext is { IsDefault: false } || string.IsNullOrEmpty(_primaryKeyColumn) || _mapping.IsSqlQuery)
        {
            return $"({predicate} OR {_geometryColumn} IS NULL)";
        }

        // Split via UNION ALL so PostgreSQL uses the GiST spatial index and null-geometry
        // index independently instead of scanning every page of the spatial index for OR IS NULL.
        return $"{_primaryKeyColumn} IN (SELECT {_primaryKeyColumn} FROM {_qualifiedTableName} WHERE {predicate} UNION ALL SELECT {_primaryKeyColumn} FROM {_qualifiedTableName} WHERE {_geometryColumn} IS NULL)";
    }

    private string BuildSpatialRelationshipPredicate(FeatureQuery query, SqlBuilder sql, string geometryColumn)
    {
        var filter = query.SpatialFilter!.Value;
        var filterGeometry = BuildFilterGeometryExpression(query, sql);
        if (filter.Distance is > 0 &&
            filter.SpatialRelationship is not (SpatialRelationship.WithinDistance
                or SpatialRelationship.BeyondDistance
                or SpatialRelationship.NearestNeighbor))
        {
            filterGeometry = BufferFilterGeometry(filterGeometry, query, sql);
        }

        return filter.SpatialRelationship switch
        {
            // GSR Within and Contains describe the filter relative to the feature.
            // Both predicates must lead with the filter geometry.
            SpatialRelationship.Within => $"ST_Within({filterGeometry}, {geometryColumn})",
            SpatialRelationship.Contains => $"ST_Contains({filterGeometry}, {geometryColumn})",
            SpatialRelationship.EnvelopeIntersects => filter.AntimeridianSplit
                ? $"({geometryColumn} && ST_GeometryN({filterGeometry}, 1) OR {geometryColumn} && ST_GeometryN({filterGeometry}, 2))"
                : $"{geometryColumn} && {filterGeometry}",
            SpatialRelationship.Crosses => $"ST_Crosses({geometryColumn}, {filterGeometry})",
            SpatialRelationship.Touches => $"ST_Touches({geometryColumn}, {filterGeometry})",
            SpatialRelationship.Overlaps => $"ST_Overlaps({geometryColumn}, {filterGeometry})",
            SpatialRelationship.Disjoint => $"ST_Disjoint({geometryColumn}, {filterGeometry})",
            SpatialRelationship.Equals => $"ST_Equals({geometryColumn}, {filterGeometry})",
            SpatialRelationship.Relation => BuildRelationPredicate((geometryColumn, filterGeometry), filter, sql),
            SpatialRelationship.WithinDistance => BuildDistancePredicate(geometryColumn, filterGeometry, filter, sql, beyond: false),
            SpatialRelationship.BeyondDistance => BuildDistancePredicate(geometryColumn, filterGeometry, filter, sql, beyond: true),
            _ => filter.AntimeridianSplit
                ? $"({geometryColumn} && ST_GeometryN({filterGeometry}, 1) OR {geometryColumn} && ST_GeometryN({filterGeometry}, 2)) AND ST_Intersects({geometryColumn}, {filterGeometry})"
                : $"ST_Intersects({geometryColumn}, {filterGeometry})"
        };
    }

    private string BuildFilterGeometryExpression(FeatureQuery query, SqlBuilder sql)
    {
        var filter = query.SpatialFilter!.Value;
        if (filter.IsSimpleEnvelope &&
            filter.EnvelopeMinX.HasValue &&
            filter.EnvelopeMinY.HasValue &&
            filter.EnvelopeMaxX.HasValue &&
            filter.EnvelopeMaxY.HasValue)
        {
            var srid = filter.Srid ?? _advertisedSrid;
            var envelope = BindEnvelope(filter, sql).MakeEnvelope(srid);
            if (filter.EnvelopeMaxX.Value <= filter.EnvelopeMinX.Value ||
                filter.EnvelopeMaxY.Value <= filter.EnvelopeMinY.Value)
            {
                // A box collapsed to a point or line (an OGC bbox=x,y,x,y) makes ST_MakeEnvelope
                // a zero-area polygon that GEOS treats as intersecting nothing, dropping the
                // features exactly on it. ST_Envelope reduces it to the POINT or LINESTRING it is.
                envelope = $"ST_Envelope({envelope})";
            }

            return TransformFilterGeometryIfNeeded(envelope, new DatumTransformSql.FilterTransform(srid, _storageSrid, query.SpatialFilterDatumTransformation)
            {
                Relationship = filter.SpatialRelationship,
                IsEnvelope = true,
            });
        }

        var geometryParameter = sql.AddParameter(filter.Geometry);
        var sourceSrid = filter.Srid ?? _advertisedSrid;
        var rawGeometry = $"ST_GeomFromEWKB({geometryParameter})";
        var geometry = $"ST_SetSRID({rawGeometry}, COALESCE(NULLIF(ST_SRID({rawGeometry}), 0), {sourceSrid}))";
        return TransformFilterGeometryIfNeeded(geometry, new DatumTransformSql.FilterTransform(sourceSrid, _storageSrid, query.SpatialFilterDatumTransformation)
        {
            Relationship = filter.SpatialRelationship,
            IsEnvelope = filter.IsSimpleEnvelope,
        });
    }

    private static string TransformFilterGeometryIfNeeded(string geometryExpression, DatumTransformSql.FilterTransform transform)
        => transform.FromSrid == transform.ToSrid
            ? geometryExpression
            : DatumTransformSql.BuildFilterTransformExpression(geometryExpression, transform);

    private string BuildDistancePredicate(
        string geometryColumn,
        string filterGeometry,
        SpatialFilter filter,
        SqlBuilder sql,
        bool beyond)
    {
        var distance = ConvertDistanceToMeters(filter.Distance ?? 0d, filter.DistanceUnit);
        return BuildDistancePredicateSql(geometryColumn, filterGeometry, _storageSrid, distance, beyond, sql.AddParameter);
    }

    internal static string BuildDistancePredicateSql(
        string geometryColumn,
        string filterGeometry,
        int storageSrid,
        double distanceInMeters,
        bool beyond,
        Func<object?, string> addParameter)
    {
        var geographyColumn = ToWgs84Geography(geometryColumn, storageSrid);
        var geographyFilter = ToWgs84Geography(filterGeometry, storageSrid);
        var distanceParam = addParameter(distanceInMeters);
        if (beyond)
        {
            return $"ST_Distance({geographyColumn}, {geographyFilter}) > {distanceParam}";
        }

        var prefilter = FeatureQueryBuilder.BuildDistanceEnvelopePrefilter(
            geometryColumn, filterGeometry, geographyFilter, distanceInMeters, storageSrid);
        return $"{prefilter} AND ST_DWithin({geographyColumn}, {geographyFilter}, {distanceParam})";
    }

    private static double ConvertDistanceToMeters(double distance, DistanceUnit unit)
        => unit switch
        {
            DistanceUnit.Feet => distance * 0.3048d,
            DistanceUnit.Kilometers => distance * 1000d,
            DistanceUnit.Miles => distance * 1609.344d,
            _ => distance
        };

    private void AppendOrderBy(SqlBuilder sql, FeatureQuery query)
        => sql.Append(CultureInfo.InvariantCulture,
            $" ORDER BY {string.Join(", ", BuildOrderExpressions(sql, query).Select(term => term.Expression + term.Suffix))}");

    private IEnumerable<(string Expression, string Suffix)> BuildOrderExpressions(SqlBuilder sql, FeatureQuery query)
    {
        if (IsNearestNeighborQuery(query))
        {
            yield return (BuildNearestNeighborOrderExpression(query, sql), string.Empty);
            yield return (_primaryKeyColumn, string.Empty);
            yield break;
        }

        if (query.OrderBy.HasValue && !query.OrderBy.Value.IsDefaultOrEmpty)
        {
            var ordersByPrimaryKey = false;
            foreach (var clause in query.OrderBy.Value)
            {
                var column = ResolveSortColumnExpression(clause.Field, sql);
                ordersByPrimaryKey |= column.Equals(_primaryKeyColumn, StringComparison.Ordinal);
                yield return (OrdersTextByCodePoint(clause) ? FeatureQueryBuilder.InCodePointOrder(column) : column,
                    $" {(clause.Ascending ? "ASC" : "DESC")}{FeatureQueryBuilder.GetNullOrderingSuffix(clause.NullOrdering)}");
            }

            if ((query.Limit.HasValue || query.Offset.HasValue) && !ordersByPrimaryKey)
            {
                yield return (_primaryKeyColumn, string.Empty);
            }
            yield break;
        }

        yield return (_primaryKeyColumn, string.Empty);
    }

    private bool OrdersTextByCodePoint(OrderByClause clause)
        => clause.ByCodePoint && TryResolveFieldType(clause.Field) is MetadataV2FieldType.String;

    private void AppendDistinctOrderBy(SqlBuilder sql, FeatureQuery query)
    {
        if (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty)
        {
            sql.Append(CultureInfo.InvariantCulture, " ORDER BY attributes");
            return;
        }

        var clauses = new List<string>();
        foreach (var clause in query.OrderBy.Value)
        {
            var key = sql.AddParameter(clause.Field);
            var valueText = $"(attributes::jsonb ->> {key}::text)";
            var expression = TryResolveFieldType(clause.Field) is { } fieldType && IsNumericFieldType(fieldType)
                ? BuildLenientNumericExpression(valueText)
                : $"NULLIF({valueText}, '')";
            clauses.Add($"{expression} {(clause.Ascending ? "ASC" : "DESC")}{FeatureQueryBuilder.GetNullOrderingSuffix(clause.NullOrdering)}");
        }

        clauses.Add("attributes ASC");
        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", clauses)}");
    }

    private static void AppendPagination(SqlBuilder sql, FeatureQuery query, bool probeLimit = false)
    {
        if ((probeLimit ? ResolveRowLimitWithProbe(query) : ResolveRowLimit(query)) is { } limit)
        {
            sql.Append(CultureInfo.InvariantCulture, $" LIMIT {sql.AddParameter(limit)}");
        }

        if (query.Offset.HasValue)
        {
            sql.Append(CultureInfo.InvariantCulture, $" OFFSET {sql.AddParameter(query.Offset.Value)}");
        }
    }

    private static int? ResolveRowLimit(FeatureQuery query)
        => IsNearestNeighborQuery(query) ? query.ResolveNearestNeighborRowLimit() : query.Limit;

    // A nearest-neighbour page needs the probe row only when its count reaches past the page.
    private static int? ResolveRowLimitWithProbe(FeatureQuery query)
        => IsNearestNeighborQuery(query) && !query.NearestNeighborCountExceedsLimit()
            ? ResolveRowLimit(query)
            : checked(ResolveRowLimit(query) + 1);

    private string ParseWhereClause(string whereClause, SqlBuilder sql)
    {
        var trimmed = whereClause.Trim();
        if (LegacyWhereClauseParser.IsTrueLiteral(trimmed))
        {
            return "TRUE";
        }

        var expressions = SplitOnAnd(trimmed);
        var parameterizedExpressions = new List<string>(expressions.Count);
        foreach (var expression in LegacyWhereClauseParser.Parse(expressions, LegacyWhereGrammar.StorageMapped, UnsupportedWhereClauseMessage))
        {
            var nullMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.NullCheck)
            {
                var nullColumn = ResolveWhereColumnExpression(nullMatch.Groups["field"].Value, sql);
                var notClause = string.IsNullOrWhiteSpace(nullMatch.Groups["not"].Value) ? string.Empty : "NOT ";
                parameterizedExpressions.Add($"{nullColumn} IS {notClause}NULL");
                continue;
            }

            var inMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.In)
            {
                var inField = inMatch.Groups["field"].Value;
                var inColumn = ResolveWhereColumnExpression(inField, sql);
                var placeholders = LegacyWhereClauseParser.SplitValueTokens(inMatch.Groups["values"].Value)
                    .Select(valueToken => AddWhereValueParameter(inField, valueToken, forceText: false, sql));
                parameterizedExpressions.Add($"{inColumn} IN ({string.Join(", ", placeholders)})");
                continue;
            }

            var comparisonMatch = expression.Match;

            var fieldName = comparisonMatch.Groups["field"].Value;
            var normalizedOperator = LegacyWhereClauseParser.NormalizeOperator(comparisonMatch.Groups["op"].Value, LegacyWhereGrammar.StorageMapped, UnsupportedWhereClauseMessage);
            var forceText = normalizedOperator.Contains("LIKE", StringComparison.OrdinalIgnoreCase);
            var column = forceText ? ResolveColumnExpression(fieldName, sql) : ResolveWhereColumnExpression(fieldName, sql);
            var valueParameter = AddWhereValueParameter(fieldName, comparisonMatch.Groups["value"].Value, forceText, sql);
            parameterizedExpressions.Add($"{column} {normalizedOperator} {valueParameter}");
        }

        return string.Join(" AND ", parameterizedExpressions);
    }

    private bool IsJsonNumericField(string fieldName)
        => !string.IsNullOrWhiteSpace(_mapping.AttributesColumn)
           && !fieldName.Equals(_primaryIdFieldName, StringComparison.OrdinalIgnoreCase)
           && TryResolveFieldType(fieldName) is { } type
           && IsNumericFieldType(type);

    private string ResolveWhereColumnExpression(
        string fieldName,
        SqlBuilder sql,
        ColumnLookupOrder lookupOrder = ColumnLookupOrder.PublishedFirst)
    {
        var column = ResolveColumnExpression(fieldName, sql, lookupOrder);
        // Raw Where callers do not pass through the canonical typed SQL translator.
        // JSONB ->> is text, so numeric comparisons otherwise raise PostgreSQL 42883.
        // Reuse the aggregate path's empty-string/null handling and numeric precision.
        return IsJsonNumericField(fieldName) ? BuildNullableNumericExpression(column) : column;
    }

    private string AddWhereValueParameter(string fieldName, string valueToken, bool forceText, SqlBuilder sql)
    {
        var parameter = sql.AddParameter(LegacyWhereClauseParser.ParseValueToken(valueToken, forceText ? LegacyWhereValuePolicy.Text : LegacyWhereValuePolicy.NumericOrText));
        // A quoted numeric literal is bound as text; cast it too so both quoted and
        // unquoted operands use the declared numeric field's comparison semantics.
        return !forceText && IsJsonNumericField(fieldName) ? $"{parameter}::numeric" : parameter;
    }

    private string ResolveColumnExpression(
        string fieldName,
        SqlBuilder sql,
        ColumnLookupOrder lookupOrder = ColumnLookupOrder.PublishedFirst)
    {
        // OGC API Features uses the synthetic property name "geometry" in CQL2 filters
        // to refer to the primary geometry field regardless of the resource's actual
        // geometry field name (e.g. "shape", "geom", "wkb_geometry"). Map it here so
        // SQL fragments emitted by the filter translator resolve to the storage column.
        if (fieldName.Equals("geometry", StringComparison.OrdinalIgnoreCase) &&
            !_resource.SchemaFields.Any(f => f.Name.Equals("geometry", StringComparison.OrdinalIgnoreCase)))
        {
            if (_geometryColumn == null)
            {
                throw new ArgumentException($"Resource '{_resource.Metadata.Name}' does not define a geometry column.");
            }
            return _geometryColumn;
        }

        var field = FindSchemaField(fieldName, lookupOrder);
        if (field == null)
        {
            if (IsObjectIdField(fieldName))
            {
                return _primaryKeyColumn;
            }

            throw new ArgumentException($"Field '{fieldName}' was not found on resource '{_resource.Metadata.Name}'.");
        }

        return ResolveFieldColumnExpression(field, sql);
    }

    // Caller-supplied filters and projections prefer published field names so another field's
    // physical SourceColumn cannot shadow them; server-enforced filters keep declaration order.
    private MetadataV2Field? FindSchemaField(string fieldName, ColumnLookupOrder lookupOrder)
    {
        if (lookupOrder == ColumnLookupOrder.DeclarationOrder)
        {
            return _resource.SchemaFields.FirstOrDefault(candidate =>
                candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase)
                || (!_mapping.StoresAttributesAsDocument && string.Equals(candidate.SourceColumn, fieldName, StringComparison.Ordinal)));
        }

        return _resource.SchemaFields.FirstOrDefault(candidate =>
                candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
            ?? (_mapping.StoresAttributesAsDocument
                ? null
                : _resource.SchemaFields.FirstOrDefault(candidate =>
                    string.Equals(candidate.SourceColumn, fieldName, StringComparison.Ordinal)));
    }

    private string ResolveFieldColumnExpression(MetadataV2Field field, SqlBuilder sql)
    {
        if (field.Name.Equals(_primaryIdFieldName, StringComparison.OrdinalIgnoreCase))
        {
            return _primaryKeyColumn;
        }

        if (field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
        {
            if (_geometryColumn == null)
            {
                throw new ArgumentException($"Resource '{_resource.Metadata.Name}' does not define a geometry column.");
            }

            return _geometryColumn;
        }

        // When the storage binding declares an attributes JSONB column, scalar fields
        // are persisted inside that JSONB blob rather than as individual columns. Route
        // WHERE/ORDER BY references through the JSONB accessor so the emitted SQL
        // matches the on-disk shape (the BuildAttributesExpressionChunk projection does
        // the same on the SELECT side).
        if (!string.IsNullOrWhiteSpace(_mapping.AttributesColumn))
        {
            var jsonbAccessor = ValidateAndQuoteIdentifier(_mapping.AttributesColumn!);
            return $"({jsonbAccessor} ->> {sql.AddParameter(field.Name)}::text)";
        }

        return QuoteSourceColumn(field);
    }

    private string ResolveSortColumnExpression(string fieldName, SqlBuilder sql)
    {
        // Sort keys are validated and masked by published name. A different
        // field's physical column may have the same spelling.
        var field = _resource.SchemaFields.FirstOrDefault(candidate =>
            candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        if (field is null)
        {
            return ResolveColumnExpression(fieldName, sql);
        }

        var column = ResolveFieldColumnExpression(field, sql);
        if (!_mapping.StoresAttributesAsDocument || !column.StartsWith('(') || !column.Contains("->>", StringComparison.Ordinal))
        {
            return column;
        }

        var sortCast = field.Type switch
        {
            MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => "::bigint",
            MetadataV2FieldType.Double or MetadataV2FieldType.Float => "::double precision",
            MetadataV2FieldType.Decimal => "::numeric",
            MetadataV2FieldType.Boolean => "::boolean",
            MetadataV2FieldType.Uuid => "::uuid",
            MetadataV2FieldType.DateTime
                or MetadataV2FieldType.TimestampOffset
                or MetadataV2FieldType.Date
                or MetadataV2FieldType.Time => null,
            _ => null,
        };

        return IsTemporalFieldType(field.Type)
            ? FeatureQueryBuilder.BuildEpochAwareTemporalExpression(column, field.Type)
            : sortCast is null ? column : $"NULLIF(({column})::text, ''){sortCast}";
    }

    private MetadataV2Field ResolveFieldDefinition(string fieldName)
    {
        return _resource.SchemaFields.FirstOrDefault(candidate =>
                candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
            ?? (IsObjectIdField(fieldName)
                ? new MetadataV2Field { Name = fieldName, Type = MetadataV2FieldType.BigInteger }
                : throw new ArgumentException($"Field '{fieldName}' was not found on resource '{_resource.Metadata.Name}'."));
    }

    private static int ResolveDistanceOrdinal(NpgsqlDataReader reader, NativeAttributeDecoder? nativeAttributes)
    {
        var metadataEndOrdinal = nativeAttributes?.FirstOrdinal ?? reader.FieldCount;
        for (var i = 3; i < metadataEndOrdinal; i++)
        {
            if (reader.GetName(i).Equals(FeatureQueryEncoding.InternalDistanceColumn, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private readonly struct MappedFeatureRowContext
    {
        public NativeAttributeDecoder? NativeAttributes { get; init; }
        public required FeatureAttributeReadContext AttributesReader { get; init; }
        public int? DistanceOrdinal { get; init; }

        // A distinct row aggregates many features: it has no key of its own, only the values it projects.
        public bool IsDistinctRow { get; init; }

        public string[]? NumericDecimalFields { get; init; }
    }

    private Feature ReadFeature(NpgsqlDataReader reader, MappedFeatureRowContext context)
        => ReadFeatureRow(reader, context).Feature;

    private static void ReadStoredAttributes(
        NpgsqlDataReader reader,
        MappedFeatureRowContext context,
        Dictionary<string, object?> attributes)
    {
        if (!reader.IsDBNull(2) && (context.NativeAttributes is null || context.NativeAttributes.HasJsonFallback))
        {
            context.AttributesReader.ReadInto(reader, 2, attributes);
        }

        context.NativeAttributes?.ReadInto(reader, attributes);
        ExactDecimalAttributes.ReadAsNumbers(context.NumericDecimalFields ?? [], attributes);
    }

    private FeatureRowRead ReadFeatureRow(NpgsqlDataReader reader, MappedFeatureRowContext context)
    {
        var id = ReadKey(reader);
        var geometry = ReadGeometryBytes(reader, 1);
        var attributesDictionary = _dictionaryPool.Get();

        try
        {
            ReadStoredAttributes(reader, context, attributesDictionary);
            if (_injectObjectId)
            {
                attributesDictionary[FieldNames.ObjectId] = id;
            }

            if (_documentStorePrimaryIdName is not null && !context.IsDistinctRow)
            {
                attributesDictionary[_documentStorePrimaryIdName] = id;
            }

            var resolvedDistanceOrdinal = context.DistanceOrdinal ?? ResolveDistanceOrdinal(reader, context.NativeAttributes);
            if (resolvedDistanceOrdinal >= 0)
            {
                attributesDictionary[FeatureQueryEncoding.PublicDistanceColumn] = reader.IsDBNull(resolvedDistanceOrdinal)
                    ? null
                    : reader.GetFieldValue<double>(resolvedDistanceOrdinal);
            }

            return new FeatureRowRead { Feature = Feature.Create(id, geometry.Bytes, attributesDictionary.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase)), GeometryOmitted = geometry.Omitted };
        }
        finally
        {
            attributesDictionary.Clear();
            _dictionaryPool.Return(attributesDictionary);
        }
    }

    private async Task<NpgsqlConnectionLease> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var lease = await OpenRawConnectionAsync(cancellationToken).ConfigureAwait(false);
        return _compiledSqlQuery is not null
            ? await WrapSqlQueryReadOnlyLeaseAsync(lease, statementBudget: null, cancellationToken).ConfigureAwait(false)
            : lease;
    }

    private async Task<NpgsqlConnectionLease> OpenRawConnectionAsync(CancellationToken cancellationToken)
    {
        if (await TryOpenRecentlyUnwrappedAsync(cancellationToken).ConfigureAwait(false) is { } reused)
        {
            return reused;
        }

        var connectionString = await ResolveBoundConnectionStringAsync(cancellationToken).ConfigureAwait(false);
        if (connectionString == null)
        {
            // Return the provider's lease intact: for a gated/secure provider the lease's
            // wrapper (e.g. SemaphoreReleasingConnection) releases the QueryConcurrencyGate
            // slot on disposal. Down-casting to NpgsqlConnection here would drop that wrapper
            // and permanently leak the gate slot on every read.
            return await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_boundConnectionProvider is null)
        {
            throw new InvalidOperationException("Managed source-bound PostGIS connections are not configured.");
        }

        return await OpenBoundConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> ResolveBoundConnectionStringAsync(CancellationToken cancellationToken = default)
    {
        if (_connection == null)
        {
            return null;
        }

        if (!_connection.IsActive)
        {
            throw new DataConnectionInactiveException($"Connection '{_connection.Name}' is inactive.");
        }

        // Memoized: a KMS/Data-Protection-backed decrypt would otherwise run twice per
        // read (count + select) on the hot path. Benign race — duplicate resolution is
        // idempotent and the binding is immutable for the reader instance lifetime.
        if (_resolvedBoundConnectionString is { } cached)
        {
            return cached;
        }

        if (!_connection.IsEncrypted && !string.IsNullOrWhiteSpace(_connection.ConnectionString))
        {
            return _resolvedBoundConnectionString = _connection.ConnectionString;
        }

        if (_connection.EncryptedConnectionString.Length > 0 && _connectionEncryptionService != null)
        {
            var unwrap = BeginUnwrap();
            var resolution = _connectionEncryptionService is IBoundReadConnectionDecryptor managed && !string.IsNullOrWhiteSpace(_connection.Id)
                ? managed.DecryptForBoundReadAsync(_connection)
                : _connectionEncryptionService.DecryptConnectionStringAsync(
                    _connection.ConnectionId, _connection.EncryptedConnectionString, _connection.EncryptionKeyVersion);
            var decrypted = await resolution.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(decrypted))
            {
                RememberUnwrap(unwrap);
                return _resolvedBoundConnectionString = decrypted;
            }
        }

        // An external secret reference resolves through the operator-allow-listed resolver, the
        // same path the admin connection test and the secure resolver use.
        // A refusal or lookup failure falls through to the loud failure below, never to the
        // default database.
        if (!string.IsNullOrWhiteSpace(_connection.SecretRef)
            && _secretReferenceResolver is not null
            && _resolvedConnectionStringValidator is not null)
        {
            try
            {
                var resolved = StoredSslModeApplier.Apply(
                    _connection,
                    await _secretReferenceResolver.ResolveDataConnectionSecretAsync(_connection.SecretRef, cancellationToken).ConfigureAwait(false));
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    // The referenced value can change after registration, so it gets the same
                    // keyword, search-path, TLS and host allow-list checks SecureConnectionResolver
                    // applies before anything connects. A rejection is not a resolution failure to
                    // swallow: it propagates.
                    await _resolvedConnectionStringValidator
                        .ValidateConnectionStringAsync(_connection, resolved, cancellationToken).ConfigureAwait(false);
                    return _resolvedBoundConnectionString = resolved;
                }
            }
            catch (RequestSecretReferenceException)
            {
                LogSecretReferenceUnresolved(_logger, _qualifiedTableName, _connection.Id);
            }
        }

        // No bound connection string could be resolved. Decide whether to fall back to the
        // default catalog connection (the same source render + OGC reads use) or to fail
        // loudly. The single-DB / default-connection deployment is the common case: a layer
        // is bound to a placeholder connection that carries no distinct connection-string
        // material at all, which means "read from the default database". Falling back there
        // is correct.
        //
        // When the binding *does* carry connection-string material that we simply cannot
        // unlock (encrypted bytes with no/failed decryption service, or an external secret
        // reference), the resource genuinely points at a specific, distinct source. Falling
        // back would silently query a same-named table in the wrong database — a tenant /
        // data-source isolation hazard — so fail loudly instead.
        if (ShouldFailInsteadOfDefaultFallback(_connection, _connectionEncryptionService))
        {
            throw new InvalidOperationException(
                $"Storage-mapped table '{_qualifiedTableName}' is bound to data connection '{_connection.Id}' "
                + "but no usable connection string could be resolved for it. "
                + (_connection.IsEncrypted && _connection.EncryptedConnectionString.Length > 0 && _connectionEncryptionService is null
                    ? "The connection is encrypted and no connection encryption service is registered."
                    : "The connection has encrypted or externally referenced credentials that could not be decrypted."));
        }

        // An empty/whitespace connection ID is the "use the default connection" sentinel.
        // When such a binding also carries leftover credential material we could not
        // unlock — e.g. stale encrypted bytes that won't decrypt with the current master
        // key — we still fall back to the default connection, but log a Warning so a
        // genuine misconfiguration (an empty ID that was meant to be a real, distinct
        // source) remains visible in operations.
        if (string.IsNullOrWhiteSpace(_connection.Id)
            && (_connection.EncryptedConnectionString.Length > 0 || !string.IsNullOrWhiteSpace(_connection.SecretRef)))
        {
            LogEmptyIdFallbackPastUnresolvedCredentials(_logger, _qualifiedTableName);
            return null;
        }

        // Empty/placeholder binding — use the default connection (single-DB deployment).
        LogDefaultConnectionFallback(_logger, _qualifiedTableName, _connection.Id);
        return null;
    }

    [LoggerMessage(
        EventId = 7143,
        Level = LogLevel.Warning,
        Message = "Storage-mapped table {Table} is bound to data connection '{ConnectionId}' whose secret "
            + "reference was refused by the request secret-reference policy or could not be resolved. Check "
            + "Security:RequestSecretReferences:AllowedSecretReferencePrefixes and the host's access to the secret.")]
    private static partial void LogSecretReferenceUnresolved(ILogger logger, string table, string connectionId);

    [LoggerMessage(
        EventId = 7110,
        Level = LogLevel.Warning,
        Message = "Storage-mapped table {Table} is bound to data connection '{ConnectionId}' which carries no "
            + "connection-string material; falling back to the default database connection.")]
    private static partial void LogDefaultConnectionFallback(ILogger logger, string table, string connectionId);

    [LoggerMessage(
        EventId = 7111,
        Level = LogLevel.Warning,
        Message = "Storage-mapped table {Table} is bound to a data connection with an empty ID (the "
            + "default-connection sentinel) that still carries unresolved encrypted or externally "
            + "referenced credentials. Falling back to the default database connection; if this binding "
            + "was meant to target a distinct source, give it a non-empty connection ID.")]
    private static partial void LogEmptyIdFallbackPastUnresolvedCredentials(ILogger logger, string table);

    internal static bool ShouldFailInsteadOfDefaultFallback(
        DataConnection connection,
        IConnectionEncryptionService? connectionEncryptionService)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (string.IsNullOrWhiteSpace(connection.Id))
        {
            // Empty/whitespace ID is the default-connection sentinel — it never named a
            // distinct source, so fall back to the default database even if stale encrypted
            // bytes or a secret reference linger on the record. (ResolveBoundConnectionStringAsync
            // logs a Warning for that case so a real misconfiguration stays visible.)
            return false;
        }

        if (connection.EncryptedConnectionString.Length > 0)
        {
            // Encrypted credentials exist but could not be turned into a usable string
            // (no service, or decryption returned empty) — a real, distinct source we
            // cannot reach. Fail rather than fall back to the wrong database.
            return true;
        }

        if (!string.IsNullOrWhiteSpace(connection.SecretRef))
        {
            // Credentials live in an external secret store the runtime did not resolve.
            return true;
        }

        // No connection-string material of any kind: an empty/placeholder binding standing
        // in for the default connection. Safe to fall back.
        return false;
    }

    private static CachedPlanReadRequest CreateCachedPlanReadRequest(
        NpgsqlConnectionLease lease,
        SqlBuilder sql,
        string operation)
    {
        if (sql.SmallintComparison is not null)
        {
            throw new InvalidOperationException("A smallint query requires its type-verification batch.");
        }

        return new CachedPlanReadRequest
        {
            Connection = lease.Connection,
            Sql = sql.ToString(),
            ConfigureParameters = cmd => sql.BindTo(cmd.Parameters),
            Transaction = lease.Transaction,
            Operation = operation
        };
    }

    private async Task<OwnedNpgsqlDataReader> ExecuteReaderWithPlanHealAsync(
        CachedPlanReadRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PostgresCachedPlanHealer.ExecuteReaderAsync(request, _planHealContext, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (IsPossibleSchemaDrift(exception))
        {
            await ThrowIfSchemaDriftAsync(exception, new SchemaDriftProbe(request.Connection, request.Transaction), cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task<object?> ExecuteScalarWithPlanHealAsync(
        CachedPlanReadRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PostgresCachedPlanHealer.ExecuteScalarAsync(request, _planHealContext, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (IsPossibleSchemaDrift(exception))
        {
            await ThrowIfSchemaDriftAsync(exception, new SchemaDriftProbe(request.Connection, request.Transaction), cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
    }

    private static NpgsqlCommand CreateReadCommand(NpgsqlConnectionLease lease, SqlBuilder sql)
    {
        if (sql.SmallintComparison is not null)
        {
            throw new InvalidOperationException("A smallint query requires its type-verification batch.");
        }

        var command = PostgresSqlSafety.CreateReadCommand(lease.Connection, sql.ToString());
        command.Transaction = lease.Transaction;
        sql.BindTo(command.Parameters);

        return command;
    }

    private static string QuoteQualifiedTableName(FeatureStorageMapping mapping)
    {
        var table = ValidateAndQuoteIdentifier(mapping.TableName);
        if (string.IsNullOrWhiteSpace(mapping.SchemaName))
        {
            return table;
        }

        return $"{ValidateAndQuoteIdentifier(mapping.SchemaName!)}.{table}";
    }

    private static string QuoteAttributeFieldAlias(string fieldName)
    {
        var sanitized = fieldName.Trim();
        if (!FeatureQueryBuilder.IsValidEncodedColumnAlias(sanitized))
        {
            // FeatureServerQueryExecutor maps provider ArgumentException failures to
            // its client-safe invalid-query response instead of leaking a provider 500.
            throw new ArgumentException($"Invalid PostGIS encoded projection alias '{fieldName}'.");
        }

        return SqlIdentifier.QuoteIdentifier(sanitized);
    }

    private static string ValidateAndQuoteIdentifier(string identifier)
    {
        var sanitized = identifier.Trim();
        if (!IsSafeIdentifier(sanitized))
        {
            throw new InvalidOperationException($"Invalid PostGIS identifier '{identifier}'.");
        }

        return SqlIdentifier.QuoteIdentifier(sanitized);
    }

    private static string SourceColumnOf(MetadataV2Field field) => field.SourceColumn ?? field.Name;

    private static string QuoteSourceColumn(MetadataV2Field field)
    {
        var column = SourceColumnOf(field);
        if (!SqlIdentifier.IsQuotableIdentifier(column))
        {
            throw new InvalidOperationException($"Invalid PostGIS column '{column}'.");
        }

        return SqlIdentifier.QuoteIdentifier(column);
    }

    private string QuoteFieldColumn(string fieldName)
        => QuoteSourceColumn(_resource.SchemaFields.FirstOrDefault(candidate =>
                candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
            ?? new MetadataV2Field { Name = fieldName });

    // Column names may use any script (a table column `名前` is as legitimate as `name`);
    // the predicate still rejects quotes, whitespace and control characters and enforces
    // the 63-byte limit before the name reaches QuoteIdentifier.
    private static bool IsSafeIdentifier(string identifier)
        => SqlIdentifier.IsUnicodeIdentifier(identifier);

    private string BuildDistanceSelectExpression(FeatureQuery query, SqlBuilder sql)
    {
        var spatialFilter = query.SpatialFilter;
        if (!spatialFilter.HasValue ||
            !spatialFilter.Value.ReturnDistance ||
            _geometryColumn == null)
        {
            return string.Empty;
        }

        // `returnDistance` is spec-compliant for the general layer /query operation, not
        // just KNN (esriSpatialRelNearestNeighbor): whenever a spatial filter geometry is
        // supplied, each returned feature carries its geodesic distance (meters) from that
        // query geometry under the `distance` attribute. The distance expression is the
        // same ST_Distance computation the KNN ordering uses; it works for every spatial
        // relationship because it only needs a valid filter geometry.
        var distance = sql.ForServedRows(BuildNearestNeighborDistanceExpression(query, sql));
        return $", {distance} AS {FeatureQueryEncoding.InternalDistanceColumn}";
    }

    private string BuildNearestNeighborOrderExpression(FeatureQuery query, SqlBuilder sql)
    {
        if (_geometryColumn == null)
        {
            throw new ArgumentException($"Resource '{_resource.Metadata.Name}' does not define a geometry column.");
        }

        var geometryColumn = $"{_geometryColumn}::geometry";
        var filterGeometry = BuildFilterGeometryExpression(query, sql);
        return ShouldUseGeodesicNearestNeighbor()
            ? BuildGeodesicDistanceExpression(geometryColumn, filterGeometry)
            : $"{geometryColumn} <-> {filterGeometry}";
    }

    private string BuildNearestNeighborDistanceExpression(FeatureQuery query, SqlBuilder sql)
    {
        var geometryColumn = $"{_geometryColumn}::geometry";
        var filterGeometry = BuildFilterGeometryExpression(query, sql);
        return ShouldUseGeodesicNearestNeighbor()
            ? BuildGeodesicDistanceExpression(geometryColumn, filterGeometry)
            : $"ST_Distance({geometryColumn}, {filterGeometry})";
    }

    private string BuildGeodesicDistanceExpression(string geometryColumn, string filterGeometry)
    {
        var storageSrid = _storageSrid;
        var geographyColumn = ToWgs84Geography(geometryColumn, storageSrid);
        var geographyFilter = ToWgs84Geography(filterGeometry, storageSrid);
        return $"ST_Distance({geographyColumn}, {geographyFilter})";
    }

    private bool ShouldUseGeodesicNearestNeighbor()
    {
        // The curated canonical geographic-SRID list is the primary source of truth. Until the
        // classifier unification replaces this heuristic, add a safety net: any SRID in
        // the EPSG geographic 2D range (4000-4999) that is not already on the allowlist is still a
        // lat/lon degree CRS (e.g. 4674 SIRGAS 2000, 4490 CGCS2000), so planar degree KNN would
        // silently produce meaningless "distances". Route those through the same geodesic path as
        // 4326. The narrow 4xxx-3D/geocentric exceptions (4978/4979) are out of scope for 2D KNN.
        return DistanceConversions.IsGeographicSrid(_storageSrid)
            || IsUnlistedGeographicSridRange(_storageSrid);
    }

    private static bool IsUnlistedGeographicSridRange(int srid)
        => srid is >= 4000 and <= 4999 && !DistanceConversions.IsGeographicSrid(srid);

    private static string ToWgs84Geography(string geometryExpression, int srid)
        => srid == SpatialReference.WGS84.Wkid
            ? $"{geometryExpression}::geography"
            : $"ST_Transform({geometryExpression}, {SpatialReference.WGS84.Wkid})::geography";

    private static bool IsNearestNeighborQuery(FeatureQuery query)
        => query.SpatialFilter.HasValue &&
           query.SpatialFilter.Value.SpatialRelationship == SpatialRelationship.NearestNeighbor;

    private static List<string> SplitOnAnd(string whereClause)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < whereClause.Length; i++)
        {
            var c = whereClause[i];
            if (c == '\'')
            {
                inQuotes = !inQuotes;
                current.Append(c);
                continue;
            }

            if (!inQuotes && IsAndTokenAt(whereClause, i))
            {
                parts.Add(current.ToString());
                current.Clear();
                i += 2;
                continue;
            }

            current.Append(c);
        }

        // A trailing AND leaves an empty final term; keep it so the parser rejects the clause.
        if (current.Length > 0 || parts.Count > 0)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    private static bool IsAndTokenAt(string whereClause, int index)
    {
        if (index + 3 > whereClause.Length)
        {
            return false;
        }

        if (!whereClause.AsSpan(index, 3).Equals("AND", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var previous = index > 0 ? whereClause[index - 1] : ' ';
        var next = index + 3 < whereClause.Length ? whereClause[index + 3] : ' ';
        return !IsIdentifierChar(previous) && !IsIdentifierChar(next);
    }

    // Matches the field grammar: combining marks and surrogate halves belong to the
    // identifier, so "AND" inside a name such as AND\u0301 is not a conjunction.
    private static bool IsIdentifierChar(char value)
        => char.IsLetterOrDigit(value)
            || value == '_'
            || char.IsSurrogate(value)
            || CharUnicodeInfo.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    [GeneratedRegex(
        @"@p(?<index>\d+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex SqlFilterParameterRegex();

    [GeneratedRegex(
        @"(?:""attributes""|attributes)\s*->>\s*'(?<field>(?:''|[^'])+)'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributeTextAccessRegex();

    [GeneratedRegex(
        @"(?:""attributes""|attributes)\s*->(?!>)\s*'(?<field>(?:''|[^'])+)'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributeJsonAccessRegex();

    [GeneratedRegex(
        @"\bNULLIF\(\s*(?:""attributes""|attributes)\s*->>\s*'(?<field>(?:''|[^'])+)'\s*,\s*''\s*\)\s*::\s*(?<cast>integer|bigint|real|double precision)(?![\w\[])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumericAttributeCastRegex();

    [GeneratedRegex(
        @"(?<prefix>""(?<identifier>(?:[^""]|"""")+)""\s*(?:(?:NOT\s+)?IN\s*|(?:=|<>|!=|<=|>=|<|>)\s*))(?<operand>\(\s*@p\d+(?:\s*,\s*@p\d+)*\s*\)|@p\d+)(?![\w:])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonNumericParameterPredicateRegex();

    [GeneratedRegex(
        @"""(?<identifier>(?:[^""]|"""")+)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex QuotedIdentifierRegex();

    [GeneratedRegex(
        @"\u0001(?<index>\d+)\u0002",
        RegexOptions.CultureInvariant)]
    private static partial Regex ResolvedColumnPlaceholderRegex();
}
