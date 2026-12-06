// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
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

    internal static string BuildSnapshotBlockRangeSql(SnapshotProjection projection)
        => BuildSnapshotRangeInsertSql(projection, "src.ctid >= @firstTid::tid AND src.ctid < @endTid::tid");

    // A row inserted into a block past the measured end is still copied: the tail range has no upper bound.
    internal static string BuildSnapshotTailRangeSql(SnapshotProjection projection)
        => BuildSnapshotRangeInsertSql(projection, "src.ctid >= @firstTid::tid");

    private static string BuildSnapshotRangeInsertSql(SnapshotProjection projection, string tidPredicate)
        => $"""
            WITH inserted AS (
                INSERT INTO {projection.FeaturesTable} (layer_id, geometry, attributes)
                SELECT
                    @layerId,
                    {projection.CanonicalGeometry},
                    {projection.AttributesExpression}
                FROM {projection.SourceTable} AS src
                WHERE {tidPredicate}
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

    private Task<int> CopyHeapSnapshotUnderBudgetAsync(SnapshotPageCommand page, CancellationToken cancellationToken)
        => ExecuteUnderSnapshotBudgetAsync(
            page.Transaction.Connection!,
            page.Transaction,
            (budgetToken, commandTimeout) => CopyHeapSnapshotAsync(page with { CommandTimeout = commandTimeout }, budgetToken),
            cancellationToken);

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
        var sql = range.EndBlock is null
            ? BuildSnapshotTailRangeSql(page.Projection)
            : BuildSnapshotBlockRangeSql(page.Projection);
        await using var command = new NpgsqlCommand(sql, page.Transaction.Connection, page.Transaction)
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

    // A managed-store publish names the exact features table its binding reads; the source snapshot
    // resolves it as ResolveCanonicalFeaturesSchemaAsync describes.
    private async Task<string> PrepareSnapshotTargetAsync(
        NpgsqlTransaction transaction, string? featuresSchema, CancellationToken cancellationToken)
    {
        if (featuresSchema is not null)
        {
            return $"{SqlIdentifier.QuoteIdentifier(featuresSchema)}.{SqlIdentifier.QuoteIdentifier(ManagedFeaturesTableName)}";
        }

        await SkipChangeLogForSnapshotLoadAsync(transaction, cancellationToken).ConfigureAwait(false);
        return await ResolveCanonicalFeaturesTableAsync(transaction.Connection!, transaction, cancellationToken).ConfigureAwait(false);
    }

    // Source-backed snapshot rows feed only the tile path, so their copy writes no per-row change log.
    private static async Task SkipChangeLogForSnapshotLoadAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT set_config('{SnapshotLoadSetting}', 'on', true)", transaction.Connection, transaction);
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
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
}
