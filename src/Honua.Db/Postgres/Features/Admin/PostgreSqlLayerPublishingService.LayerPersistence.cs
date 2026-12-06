// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: honua.* catalog persistence.
//
// All transactional writes against the honua catalog: locating/inserting honua.layers,
// inserting honua.layer_fields, ensuring honua.services + honua.service_layers wiring,
// resolving persisted data_connections, advancing the layer_id sequence, materializing
// features into the canonical features table, and the small read paths that hydrate
// PublishedLayerSummary (single-layer and by-id). Also hosts SetLayerEnabledCoreAsync and
// the CloneWithEnabled DTO helper used by the enable/disable surface. Grouped here so the
// catalog-mutating SQL stays together and is easy to review for transactional consistency.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Geometry;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private async Task AcquireLayerPublishLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT pg_advisory_xact_lock(
                hashtextextended('{LayersTable}:' || lower(@schema) || '.' || lower(@table), 0));
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);
        _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int?> FindExistingLayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT layer_id
            FROM {LayersTable}
            WHERE table_schema = @schema AND table_name = @table;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is int id ? id : null;
    }

    private async Task<int> InsertLayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string layerName,
        string? description,
        string schema,
        string table,
        string primaryKeyColumn,
        string? geometryColumn,
        string geometryType,
        int srid,
        int storageSrid,
        LayerExtentInsert? extent,
        bool enabled,
        string storageOptionsJson,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {LayersTable} (
                layer_name,
                description,
                table_schema,
                table_name,
                primary_key_column,
                geometry_column,
                storage_options,
                storage_srid,
                geometry_type,
                srid,
                extent,
                default_visibility,
                enabled
            )
            VALUES (
                @name,
                @description,
                @schema,
                @table,
                @primaryKeyColumn,
                @geometryColumn,
                @storageOptions,
                @storageSrid,
                @geometryType,
                @srid,
                CASE
                    WHEN @extentMinX IS NULL THEN NULL
                    ELSE ST_MakeEnvelope(@extentMinX, @extentMinY, @extentMaxX, @extentMaxY, @extentSrid)
                END,
                TRUE,
                @enabled
            )
            RETURNING layer_id;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@name", layerName);
        command.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);
        command.Parameters.AddWithValue("@primaryKeyColumn", primaryKeyColumn);
        command.Parameters.Add("@geometryColumn", NpgsqlDbType.Text).Value = (object?)geometryColumn ?? DBNull.Value;
        command.Parameters.Add("@storageOptions", NpgsqlDbType.Jsonb).Value = storageOptionsJson;
        command.Parameters.AddWithValue("@geometryType", geometryType);
        command.Parameters.AddWithValue("@srid", srid);
        command.Parameters.AddWithValue("@storageSrid", storageSrid);
        AddNullableDouble(command, "@extentMinX", extent?.MinX);
        AddNullableDouble(command, "@extentMinY", extent?.MinY);
        AddNullableDouble(command, "@extentMaxX", extent?.MaxX);
        AddNullableDouble(command, "@extentMaxY", extent?.MaxY);
        command.Parameters.AddWithValue("@extentSrid", extent?.Srid ?? CatalogExtentSrid);
        command.Parameters.AddWithValue("@enabled", enabled);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is not int layerId)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Unknown,
                "Failed to create layer.");
        }

        return layerId;
    }

    private async Task EnsureLayerSequenceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH layer_state AS (
                SELECT COALESCE(MAX(layer_id), 0) AS max_layer_id
                FROM {LayersTable}
            ),
            sequence_state AS (
                SELECT last_value, is_called
                FROM {LayersSequence}
            )
            SELECT setval(
                pg_get_serial_sequence(@layersTable, 'layer_id'),
                GREATEST(layer_state.max_layer_id, sequence_state.last_value),
                CASE
                    WHEN layer_state.max_layer_id = 0 AND sequence_state.is_called = FALSE THEN FALSE
                    ELSE TRUE
                END
            )
            FROM layer_state
            CROSS JOIN sequence_state;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@layersTable", LayersTable);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int?> FindPublishedSourceLayerAsync(
        string connectionString,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Table);
        var schema = request.Schema.Trim();
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            // The publish itself answers 404 for a schema outside this tenant; reveal nothing here.
            return null;
        }

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await FindExistingLayerAsync(connection, null, schema, request.Table.Trim(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            // No layer catalog on this connection yet, so nothing has been published from it.
            return null;
        }
    }

    public async Task<long> CountSourceRowsAsync(
        string connectionString,
        string schema,
        string table,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        schema = schema.Trim();
        table = table.Trim();
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                CommittedSinkSchemaGate.RefusalMessage(_schemaConfiguration, schema, table));
        }

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await RefuseServerFeatureTableAsync(connection, new PostGisTableLookup { Schema = schema, Table = table }, cancellationToken).ConfigureAwait(false);
            return await CountRowsBelowThresholdOrEstimateAsync(
                    connection,
                    $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}",
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.NotFound,
                $"Source table '{schema}.{table}' was not found.");
        }
    }

    private readonly int _asyncPublishRowThreshold =
        (publishingOptions ?? new LayerPublishingOptions()).GetValidatedAsyncPublishRowThreshold();

    // Counting stops one row past the async threshold; a bigger or slower source reports the
    // planner estimate instead, which is enough to route the publish to the background job.
    private async Task<long> CountRowsBelowThresholdOrEstimateAsync(
        NpgsqlConnection connection,
        string sourceTable,
        CancellationToken cancellationToken)
    {
        var aboveThreshold = (long)_asyncPublishRowThreshold + 1;
        var counted = await RunBoundedSourceScanAsync(
                connection,
                transaction => CountRowsUpToAsync(
                    new BoundedRowCount(transaction, sourceTable, aboveThreshold), cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        if (counted is { } rows && rows < aboveThreshold)
        {
            return rows;
        }

        var estimate = await EstimateRowsAsync(connection, sourceTable, cancellationToken).ConfigureAwait(false);
        return Math.Max(aboveThreshold, estimate);
    }

    private readonly record struct BoundedRowCount(NpgsqlTransaction Transaction, string SourceTable, long Limit);

    private async Task<long?> CountRowsUpToAsync(BoundedRowCount request, CancellationToken cancellationToken)
    {
        await using var command = BoundedScanCommand(
            $"SELECT COUNT(*)::bigint FROM (SELECT 1 FROM {request.SourceTable} AS src LIMIT @limit) sampled;",
            request.Transaction);
        command.Parameters.AddWithValue("limit", request.Limit);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task<long> EstimateRowsAsync(
        NpgsqlConnection connection,
        string sourceTable,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT GREATEST(reltuples, 0)::bigint FROM pg_class WHERE oid = to_regclass(@relation);",
            connection);
        command.Parameters.AddWithValue("relation", sourceTable);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long estimate ? estimate : 0;
    }

    private async Task<int> MaterializeLayerFeaturesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        string schema,
        string table,
        string? geometryColumn,
        int srid,
        IReadOnlyList<SnapshotAttribute> attributes,
        string? featuresSchema,
        CancellationToken cancellationToken)
    {
        // TODO: replace this snapshot copy with the settled
        // publish refresh/CDC path once source-of-truth policy is finalized.
        // The copy stays inside the publication transaction. Tables and materialized views page
        // by physical block range, which a TID range scan reads without scanning or sorting the
        // rest of the source. Partitioned tables page by (tableoid, ctid). Views have no ctid and
        // keep the single INSERT...SELECT.
        var sourceTable = $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}";
        // A managed or editable copy stores invalid rows repaired by the structure rule, as its publish check
        // reports; a snapshot of a source-backed layer keeps them as stored.
        var canonicalGeometry = string.IsNullOrWhiteSpace(geometryColumn)
            ? "NULL::geometry"
            : BuildCanonicalGeometryExpression($"src.{SqlIdentifier.QuoteIdentifier(geometryColumn)}");
        canonicalGeometry = featuresSchema is null ? canonicalGeometry : GeometryRepairSql.RepairedWhenInvalid(canonicalGeometry);
        var attributesExpression = BuildAttributesExpression(attributes);

        // A managed-store publish names the exact features table its binding reads; the
        // source snapshot resolves it as ResolveCanonicalFeaturesSchemaAsync describes.
        var featuresTable = featuresSchema is null
            ? await ResolveCanonicalFeaturesTableAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false)
            : $"{SqlIdentifier.QuoteIdentifier(featuresSchema)}.{SqlIdentifier.QuoteIdentifier(ManagedFeaturesTableName)}";

        if (featuresSchema is null)
        {
            await SkipChangeLogForSnapshotLoadAsync(transaction, cancellationToken).ConfigureAwait(false);
        }

        var layout = await ResolveSnapshotSourceLayoutAsync(connection, transaction, schema, table, cancellationToken)
            .ConfigureAwait(false);
        if (layout == SnapshotSourceLayout.View)
        {
            var unbounded = BuildUnboundedSnapshotSql(
                featuresTable, sourceTable, canonicalGeometry, attributesExpression);
            await using var command = new NpgsqlCommand(unbounded, connection, transaction);
            command.Parameters.AddWithValue("layerId", layerId);
            command.Parameters.AddWithValue("srid", srid);
            var result = await ExecuteSnapshotCommandAsync(command, cancellationToken).ConfigureAwait(false);
            var inserted = result is int count
                ? count
                : Convert.ToInt32(result, CultureInfo.InvariantCulture);
            await ReportSnapshotProgressAsync(inserted, inserted, layerId, cancellationToken).ConfigureAwait(false);
            return inserted;
        }

        if (layout == SnapshotSourceLayout.Heap)
        {
            var projection = new SnapshotProjection(featuresTable, sourceTable)
            {
                CanonicalGeometry = canonicalGeometry,
                AttributesExpression = attributesExpression
            };
            return await ExecuteUnderSnapshotBudgetAsync(
                connection,
                transaction,
                (budgetToken, commandTimeout) => CopyHeapSnapshotAsync(
                    new SnapshotPageCommand(transaction, projection, layerId) { Srid = srid, CommandTimeout = commandTimeout },
                    budgetToken),
                cancellationToken).ConfigureAwait(false);
        }

        var pageSql = BuildSnapshotPageSql(
            featuresTable, sourceTable, canonicalGeometry, attributesExpression);
        return await ExecuteUnderSnapshotBudgetAsync(
            connection,
            transaction,
            async (budgetToken, commandTimeout) =>
            {
                var total = await ExecuteSourceCountAsync(
                    connection, transaction, sourceTable, commandTimeout, budgetToken).ConfigureAwait(false);
                var materialized = await CopySnapshotPagesAsync(
                    _materializationBatchSize,
                    (hasCursor, tableOid, ctid, pageToken) => ExecuteSnapshotPageAsync(
                        connection,
                        transaction,
                        pageSql,
                        layerId,
                        srid,
                        hasCursor,
                        tableOid,
                        ctid,
                        commandTimeout,
                        pageToken),
                    (done, rowsTotal, reportToken) => ReportSnapshotProgressAsync(done, rowsTotal, layerId, reportToken),
                    total,
                    budgetToken).ConfigureAwait(false);
                return ToSnapshotFeatureCount(materialized);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static int ToSnapshotFeatureCount(long materialized)
        => materialized <= int.MaxValue
            ? (int)materialized
            : throw new LayerPublishingException(
                LayerPublishingErrorKind.Unknown,
                "Layer snapshot exceeds the supported feature count.");

    // Block ranges cover one heap; a table with partitions or inheritance children spans several.
    private enum SnapshotSourceLayout
    {
        View,
        Heap,
        Partitioned
    }

    internal sealed record SnapshotProjection(string FeaturesTable, string SourceTable)
    {
        public required string CanonicalGeometry { get; init; }

        public required string AttributesExpression { get; init; }
    }

    private sealed record SnapshotPageCommand(NpgsqlTransaction Transaction, SnapshotProjection Projection, int LayerId)
    {
        public required int Srid { get; init; }

        public required int CommandTimeout { get; init; }
    }

    internal readonly record struct SnapshotSourceSize(long Rows, long Blocks);

    // EndBlock is null for the last range, which reads to the end of the relation.
    internal readonly record struct SnapshotBlockRange(long FirstBlock, long? EndBlock);

    internal sealed record SnapshotBlockCopy(
        SnapshotSourceSize Size,
        int BatchSize,
        Func<SnapshotBlockRange, CancellationToken, Task<int>> CopyRange)
    {
        public Func<long, long, CancellationToken, Task>? Report { get; init; }
    }

    // Each range spans about BatchSize rows at the relation's average density.
    internal static IEnumerable<SnapshotBlockRange> PlanSnapshotBlockRanges(SnapshotSourceSize size, int batchSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(size.Rows);
        ArgumentOutOfRangeException.ThrowIfNegative(size.Blocks);

        var blocksPerRange = Math.Max(1L, (long)Math.Ceiling((double)batchSize * size.Blocks / Math.Max(size.Rows, 1L)));
        var firstBlock = 0L;
        while (size.Blocks - firstBlock > blocksPerRange)
        {
            yield return new SnapshotBlockRange(firstBlock, firstBlock + blocksPerRange);
            firstBlock += blocksPerRange;
        }

        yield return new SnapshotBlockRange(firstBlock, null);
    }

    internal static async Task<long> CopySnapshotBlockRangesAsync(SnapshotBlockCopy copy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(copy);

        long materialized = 0;
        foreach (var range in PlanSnapshotBlockRanges(copy.Size, copy.BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var inserted = await copy.CopyRange(range, cancellationToken).ConfigureAwait(false);
            if (inserted < 0)
            {
                throw new InvalidOperationException("Snapshot block range returned a negative row count.");
            }

            materialized += inserted;
            if (copy.Report is not null)
            {
                await copy.Report(materialized, Math.Max(copy.Size.Rows, materialized), cancellationToken).ConfigureAwait(false);
            }
        }

        return materialized;
    }

    // A row inserted into a block past the measured end is still copied: the last range has no upper bound.
    internal static string BuildSnapshotBlockRangeSql(SnapshotProjection projection, bool lastRange)
        => $"""
            WITH inserted AS (
                INSERT INTO {projection.FeaturesTable} (layer_id, geometry, attributes)
                SELECT
                    @layerId,
                    {projection.CanonicalGeometry},
                    {projection.AttributesExpression}
                FROM {projection.SourceTable} AS src
                WHERE src.ctid >= @firstTid::tid{(lastRange ? string.Empty : " AND src.ctid < @endTid::tid")}
                RETURNING 1
            )
            SELECT COUNT(*)::int
            FROM inserted;
            """;

    internal static string BuildSourceSizeSql(string sourceTable)
        => $"""
            SELECT
                COUNT(*)::bigint,
                pg_relation_size(@sourceTable::text::regclass) / current_setting('block_size')::bigint
            FROM {sourceTable} AS src;
            """;

    private async Task<int> CopyHeapSnapshotAsync(SnapshotPageCommand page, CancellationToken cancellationToken)
    {
        var size = await ReadSourceSizeAsync(page, cancellationToken).ConfigureAwait(false);
        var materialized = await CopySnapshotBlockRangesAsync(
            new SnapshotBlockCopy(size, _materializationBatchSize, (range, token) => ExecuteSnapshotBlockRangeAsync(page, range, token))
            {
                Report = (done, rowsTotal, token) => ReportSnapshotProgressAsync(done, rowsTotal, page.LayerId, token)
            },
            cancellationToken).ConfigureAwait(false);
        return ToSnapshotFeatureCount(materialized);
    }

    private static async Task<SnapshotSourceSize> ReadSourceSizeAsync(SnapshotPageCommand page, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            BuildSourceSizeSql(page.Projection.SourceTable), page.Transaction.Connection, page.Transaction)
        {
            CommandTimeout = page.CommandTimeout
        };
        command.Parameters.AddWithValue("sourceTable", page.Projection.SourceTable);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new SnapshotSourceSize(reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<int> ExecuteSnapshotBlockRangeAsync(
        SnapshotPageCommand page,
        SnapshotBlockRange range,
        CancellationToken cancellationToken)
    {
        var lastRange = range.EndBlock is null;
        await using var command = new NpgsqlCommand(
            BuildSnapshotBlockRangeSql(page.Projection, lastRange), page.Transaction.Connection, page.Transaction)
        {
            CommandTimeout = page.CommandTimeout
        };
        command.Parameters.AddWithValue("layerId", page.LayerId);
        command.Parameters.AddWithValue("srid", page.Srid);
        command.Parameters.AddWithValue("firstTid", NpgsqlDbType.Text, BlockStart(range.FirstBlock));
        if (range.EndBlock is { } endBlock)
        {
            command.Parameters.AddWithValue("endTid", NpgsqlDbType.Text, BlockStart(endBlock));
        }

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is int count ? count : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static string BlockStart(long block) => string.Create(CultureInfo.InvariantCulture, $"({block},0)");

    internal const string SnapshotLoadSetting = "honua.snapshot_load";

    // Source-backed snapshot rows feed only the tile path, so their copy writes no per-row change log.
    private static async Task SkipChangeLogForSnapshotLoadAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT set_config('{SnapshotLoadSetting}', 'on', true)", transaction.Connection, transaction);
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    internal readonly record struct SnapshotPage(int Inserted, uint? TableOid, string? Ctid);

    internal static async Task<long> CopySnapshotPagesAsync(
        int batchSize,
        Func<bool, uint, string?, CancellationToken, Task<SnapshotPage>> copyPage,
        Func<long, long, CancellationToken, Task>? report,
        long rowsTotal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(copyPage);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        long materialized = 0;
        var hasCursor = false;
        uint tableOid = 0;
        string? ctid = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await copyPage(hasCursor, tableOid, ctid, cancellationToken).ConfigureAwait(false);
            if (page.Inserted < 0)
            {
                throw new InvalidOperationException("Snapshot page returned a negative row count.");
            }

            materialized += page.Inserted;
            if (report is not null)
            {
                await report(materialized, rowsTotal, cancellationToken).ConfigureAwait(false);
            }

            if (page.Inserted == 0 || page.Inserted < batchSize)
            {
                return materialized;
            }

            if (page.TableOid is null || string.IsNullOrWhiteSpace(page.Ctid))
            {
                throw new InvalidOperationException(
                    "Snapshot page returned a full batch without a (tableoid, ctid) cursor.");
            }

            if (hasCursor
                && page.TableOid.Value == tableOid
                && string.Equals(page.Ctid, ctid, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Snapshot page cursor did not advance.");
            }

            hasCursor = true;
            tableOid = page.TableOid.Value;
            ctid = page.Ctid;
        }
    }

    internal static string BuildUnboundedSnapshotSql(
        string featuresTable,
        string sourceTable,
        string canonicalGeometry,
        string attributesExpression)
        => $"""
            WITH inserted AS (
                INSERT INTO {featuresTable} (layer_id, geometry, attributes)
                SELECT
                    @layerId,
                    {canonicalGeometry},
                    {attributesExpression}
                FROM {sourceTable} AS src
                RETURNING 1
            )
            SELECT COUNT(*)::int
            FROM inserted;
            """;

    // Bound the physical keys before projecting wide JSON and geometry so source sorting stays narrow.
    internal static string BuildSnapshotPageSql(
        string featuresTable,
        string sourceTable,
        string canonicalGeometry,
        string attributesExpression)
        => $"""
            WITH page_keys AS MATERIALIZED (
                SELECT src.tableoid AS source_oid, src.ctid AS source_tid
                FROM {sourceTable} AS src
                WHERE @hasCursor = FALSE
                    OR (src.tableoid, src.ctid) > (@tableOid, @ctid::tid)
                ORDER BY src.tableoid, src.ctid
                LIMIT @batchSize
            ),
            page AS MATERIALIZED (
                SELECT
                    page_keys.source_oid,
                    page_keys.source_tid,
                    {canonicalGeometry} AS geometry,
                    {attributesExpression} AS attributes
                FROM page_keys
                JOIN {sourceTable} AS src
                    ON src.tableoid = page_keys.source_oid AND src.ctid = page_keys.source_tid
                ORDER BY page_keys.source_oid, page_keys.source_tid
            ),
            inserted AS (
                INSERT INTO {featuresTable} (layer_id, geometry, attributes)
                SELECT @layerId, page.geometry, page.attributes
                FROM page
                RETURNING 1
            )
            SELECT
                (SELECT COUNT(*)::int FROM inserted),
                (SELECT page.source_oid::bigint FROM page ORDER BY page.source_oid DESC, page.source_tid DESC LIMIT 1),
                (SELECT page.source_tid::text FROM page ORDER BY page.source_oid DESC, page.source_tid DESC LIMIT 1);
            """;

    internal static string BuildSourceCountSql(string sourceTable)
        => $"SELECT COUNT(*)::bigint FROM {sourceTable} AS src;";

    private async Task ReportSnapshotProgressAsync(
        long rowsMaterialized,
        long rowsTotal,
        int layerId,
        CancellationToken cancellationToken)
    {
        Log.SnapshotBatchMaterialized(_logger, rowsMaterialized, rowsTotal, layerId);
        var progress = LayerSnapshotProgressScope.Current;
        if (progress is null)
        {
            return;
        }

        try
        {
            await progress.ReportAsync(rowsMaterialized, rowsTotal, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            Log.SnapshotProgressFailed(_logger, layerId, exception);
        }
    }

    private static async Task<SnapshotSourceLayout> ResolveSnapshotSourceLayoutAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT CASE WHEN c.relhassubclass THEN 'p' ELSE c.relkind::text END
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @table
            LIMIT 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction)
        {
            CommandTimeout = 30
        };
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        var relkind = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return relkind switch
        {
            "r" or "m" => SnapshotSourceLayout.Heap,
            "p" => SnapshotSourceLayout.Partitioned,
            _ => SnapshotSourceLayout.View
        };
    }

    private static async Task<long> ExecuteSourceCountAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sourceTable,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(BuildSourceCountSql(sourceTable), connection, transaction)
        {
            CommandTimeout = commandTimeout
        };
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? count : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private async Task<SnapshotPage> ExecuteSnapshotPageAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        int layerId,
        int srid,
        bool hasCursor,
        uint tableOid,
        string? ctid,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction)
        {
            CommandTimeout = commandTimeout
        };
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("srid", srid);
        command.Parameters.Add(new NpgsqlParameter("hasCursor", NpgsqlDbType.Boolean) { Value = hasCursor });
        command.Parameters.Add(new NpgsqlParameter("tableOid", NpgsqlDbType.Oid)
        {
            Value = hasCursor ? tableOid : 0u
        });
        command.Parameters.Add(new NpgsqlParameter("ctid", NpgsqlDbType.Text)
        {
            Value = hasCursor ? ctid ?? string.Empty : DBNull.Value
        });
        command.Parameters.AddWithValue("batchSize", _materializationBatchSize);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new SnapshotPage(0, null, null);
        }

        var inserted = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
        uint? sourceOid = null;
        if (!reader.IsDBNull(1))
        {
            var oid = reader.GetInt64(1);
            if (oid < 0 || oid > uint.MaxValue)
            {
                throw new InvalidOperationException("Snapshot page returned a tableoid outside the oid range.");
            }

            sourceOid = (uint)oid;
        }

        var sourceTid = reader.IsDBNull(2) ? null : reader.GetString(2);
        return new SnapshotPage(inserted, sourceOid, sourceTid);
    }

    private async Task<T> ExecuteUnderSnapshotBudgetAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Func<CancellationToken, int, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var commandTimeout = _materializationTimeoutSeconds + SnapshotCommandTimeoutGraceSeconds;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(_materializationTimeoutSeconds));
        try
        {
            await using var serverTimeout = new NpgsqlCommand(
                "SELECT set_config('statement_timeout', @timeout, true)", connection, transaction)
            {
                CommandTimeout = commandTimeout
            };
            serverTimeout.Parameters.AddWithValue("timeout",
                FormattableString.Invariant($"{commandTimeout}s"));
            await serverTimeout.ExecuteScalarAsync(budget.Token).ConfigureAwait(false);
            return await action(budget.Token, commandTimeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Layer snapshot materialization exceeded its {_materializationTimeoutSeconds}-second budget "
                + $"({LayerPublishingOptions.SectionName}:MaterializationTimeoutSeconds). The publication transaction "
                + "rolls back; the source table is retained.", exception);
        }
    }

    internal const int SnapshotCommandTimeoutGraceSeconds = 30;

    internal async Task<object?> ExecuteSnapshotCommandAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        if (command.Transaction is null)
        {
            throw new InvalidOperationException("Snapshot commands require a publication transaction.");
        }

        // The wall-clock budget below is the bound. The driver's read timeout is only a backstop,
        // set past the budget so expiry surfaces as a cooperative cancellation (connection stays
        // usable for the rollback) rather than a driver timeout that may break the connection.
        command.CommandTimeout = _materializationTimeoutSeconds + SnapshotCommandTimeoutGraceSeconds;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(_materializationTimeoutSeconds));

        try
        {
            // Startup options may impose a shorter server timeout even when the driver's
            // timeout is extended. Keep the override local to the publication transaction.
            await using var serverTimeout = new NpgsqlCommand(
                "SELECT set_config('statement_timeout', @timeout, true)", command.Connection, command.Transaction)
            {
                CommandTimeout = command.CommandTimeout
            };
            serverTimeout.Parameters.AddWithValue("timeout",
                FormattableString.Invariant($"{command.CommandTimeout}s"));
            await serverTimeout.ExecuteScalarAsync(budget.Token).ConfigureAwait(false);
            return await command.ExecuteScalarAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Layer snapshot materialization exceeded its {_materializationTimeoutSeconds}-second budget "
                + $"({LayerPublishingOptions.SectionName}:MaterializationTimeoutSeconds). The publication transaction "
                + "rolls back; the source table is retained.", exception);
        }
    }

    private async Task<bool> ServiceExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT EXISTS (
                SELECT 1
                FROM {ServicesTable}
                WHERE service_name = @serviceName
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is bool exists && exists;
    }

    private async Task<List<int>> ListServiceLayerIdsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT layer_id
            FROM {ServiceLayersTable}
            WHERE service_name = @serviceName
            ORDER BY layer_order, layer_id;
            """;

        var layerIds = new List<int>();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            layerIds.Add(reader.GetInt32(0));
        }

        return layerIds;
    }

    private async Task<int?> ResolveExistingServiceSridAsync(
        NpgsqlConnection connection,
        string serviceName,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        if (!await HonuaTableExistsAsync(connection, "services", cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var sql = $"""
            SELECT srid
            FROM {ServicesTable}
            WHERE service_name = @serviceName
            LIMIT 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result == null || result == DBNull.Value
            ? null
            : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private async Task InsertFieldsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        List<LayerFieldInsert> fields,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {LayerFieldsTable} (
                layer_id,
                field_name,
                field_type,
                field_order,
                max_length,
                nullable,
                default_value,
                description
            )
            VALUES (@layerId, @fieldName, @fieldType, @fieldOrder, @maxLength, @nullable, @defaultValue, @description);
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        var layerIdParameter = command.Parameters.Add("@layerId", NpgsqlDbType.Integer);
        var fieldNameParameter = command.Parameters.Add("@fieldName", NpgsqlDbType.Varchar);
        var fieldTypeParameter = command.Parameters.Add("@fieldType", NpgsqlDbType.Varchar);
        var fieldOrderParameter = command.Parameters.Add("@fieldOrder", NpgsqlDbType.Integer);
        var maxLengthParameter = command.Parameters.Add("@maxLength", NpgsqlDbType.Integer);
        var nullableParameter = command.Parameters.Add("@nullable", NpgsqlDbType.Boolean);
        var defaultValueParameter = command.Parameters.Add("@defaultValue", NpgsqlDbType.Text);
        var descriptionParameter = command.Parameters.Add("@description", NpgsqlDbType.Text);

        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            layerIdParameter.Value = layerId;
            fieldNameParameter.Value = field.Name;
            fieldTypeParameter.Value = field.Type.ToString();
            fieldOrderParameter.Value = i + 1;
            maxLengthParameter.Value = (object?)field.MaxLength ?? DBNull.Value;
            nullableParameter.Value = field.Nullable;
            defaultValueParameter.Value = (object?)field.DefaultValue ?? DBNull.Value;
            descriptionParameter.Value = (object?)field.Description ?? DBNull.Value;

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task<bool> EnsureServiceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string serviceName,
        int srid,
        Guid? connectionId,
        CancellationToken cancellationToken)
    {
        var persistedConnectionId = await ResolvePersistedConnectionIdAsync(
            connection,
            transaction,
            connectionId,
            cancellationToken);

        var sql = $"""
            INSERT INTO {ServicesTable} (
                service_name,
                description,
                srid,
                supported_formats,
                capabilities,
                connection_id
            )
            VALUES (@serviceName, @description, @srid, @formats, @capabilities, @connectionId)
            ON CONFLICT (service_name) DO NOTHING;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        command.Parameters.AddWithValue("@description", $"Honua service '{serviceName}'");
        command.Parameters.AddWithValue("@srid", srid);
        command.Parameters.AddWithValue("@formats", _defaultFormats);
        command.Parameters.AddWithValue("@capabilities", _defaultCapabilities);
        command.Parameters.AddWithValue("@connectionId", (object?)persistedConnectionId ?? DBNull.Value);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async Task<Guid?> ResolvePersistedConnectionIdAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid? connectionId,
        CancellationToken cancellationToken)
    {
        if (!connectionId.HasValue)
        {
            return null;
        }

        if (!await HasDataConnectionsTableAsync(transaction, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var connectionExistsSql = $"""
            SELECT EXISTS (
                SELECT 1
                FROM {DataConnectionsTable}
                WHERE connection_id = @connectionId
            );
            """;

        await using var connectionCommand = new NpgsqlCommand(connectionExistsSql, connection, transaction);
        connectionCommand.Parameters.AddWithValue("@connectionId", connectionId.Value);
        var connectionExists = (bool?)await connectionCommand.ExecuteScalarAsync(cancellationToken) ?? false;
        return connectionExists ? connectionId : null;
    }

    private async Task EnsureServiceLayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string serviceName,
        int layerId,
        CancellationToken cancellationToken)
    {
        var orderSql = $"""
            SELECT COALESCE(MAX(layer_order), 0) + 1
            FROM {ServiceLayersTable}
            WHERE service_name = @serviceName;
            """;

        await using var orderCommand = new NpgsqlCommand(orderSql, connection, transaction);
        orderCommand.Parameters.AddWithValue("@serviceName", serviceName);
        var orderResult = await orderCommand.ExecuteScalarAsync(cancellationToken);
        var nextOrder = Convert.ToInt32(orderResult, CultureInfo.InvariantCulture);

        var insertSql = $"""
            INSERT INTO {ServiceLayersTable} (service_name, layer_id, layer_order)
            VALUES (@serviceName, @layerId, @layerOrder)
            ON CONFLICT (service_name, layer_id) DO NOTHING;
            """;

        await using var insertCommand = new NpgsqlCommand(insertSql, connection, transaction);
        insertCommand.Parameters.AddWithValue("@serviceName", serviceName);
        insertCommand.Parameters.AddWithValue("@layerId", layerId);
        insertCommand.Parameters.AddWithValue("@layerOrder", nextOrder);

        await insertCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<PublishedLayerSummary?> GetLayerSummaryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT
                l.layer_id,
                l.layer_name,
                l.description,
                l.table_schema,
                l.table_name,
                l.primary_key_column,
                l.geometry_type,
                l.srid,
                l.enabled,
                COUNT(f.field_name)::int AS field_count
            FROM {LayersTable} l
            INNER JOIN {ServiceLayersTable} sl
                ON sl.layer_id = l.layer_id
            LEFT JOIN {LayerFieldsTable} f
                ON f.layer_id = l.layer_id
            WHERE sl.service_name = @serviceName
                AND l.layer_id = @layerId
            GROUP BY
                l.layer_id,
                l.layer_name,
                l.description,
                l.table_schema,
                l.table_name,
                l.primary_key_column,
                l.geometry_type,
                l.srid,
                l.enabled;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        command.Parameters.AddWithValue("@layerId", layerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadPublishedLayer(reader, serviceName);
    }

    private async Task<PublishedLayerSummary?> GetLayerSummaryByIdAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT
                l.layer_id,
                l.layer_name,
                l.description,
                l.table_schema,
                l.table_name,
                l.primary_key_column,
                l.geometry_type,
                l.srid,
                l.enabled,
                COUNT(f.field_name)::int AS field_count
            FROM {LayersTable} l
            LEFT JOIN {LayerFieldsTable} f
                ON f.layer_id = l.layer_id
            WHERE l.layer_id = @layerId
            GROUP BY
                l.layer_id,
                l.layer_name,
                l.description,
                l.table_schema,
                l.table_name,
                l.primary_key_column,
                l.geometry_type,
                l.srid,
                l.enabled;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@layerId", layerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadPublishedLayer(reader, DefaultServiceName);
    }

    private async Task SetLayerEnabledCoreAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {LayersTable}
            SET enabled = @enabled
            WHERE layer_id = @layerId;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@enabled", enabled);
        command.Parameters.AddWithValue("@layerId", layerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PublishedLayerSummary CloneWithEnabled(PublishedLayerSummary layer, bool enabled)
    {
        return new PublishedLayerSummary
        {
            StorageLayerId = layer.StorageLayerId,
            LayerName = layer.LayerName,
            Description = layer.Description,
            Schema = layer.Schema,
            Table = layer.Table,
            GeometryType = layer.GeometryType,
            Srid = layer.Srid,
            PrimaryKey = layer.PrimaryKey,
            FieldCount = layer.FieldCount,
            Enabled = enabled,
            ServiceName = layer.ServiceName,
            License = layer.License,
            Attribution = layer.Attribution,
            Publisher = layer.Publisher,
            LicenseUrl = layer.LicenseUrl,
            SourceUrl = layer.SourceUrl
        };
    }
}
