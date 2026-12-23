// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Observability;

internal sealed class PostgresLayerUsageStore : ILayerUsageStore
{
    internal const int ReadPageSize = 1_000;
    internal const int PruneBatchSize = 5_000;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _table;

    public PostgresLayerUsageStore(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _table = SchemaSearchPath.QualifyTable("layer_usage_samples", schemaName);
    }

    public async Task AppendAsync(IReadOnlyList<LayerUsageRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection.Connection) { EnableErrorBarriers = false };
        foreach (var record in records)
        {
            batch.BatchCommands.Add(BuildInsert(record));
        }

        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Each statement takes its own short connection, so a large backlog never holds one.
    public async Task<int> PruneAsync(LayerUsageRetention retention, CancellationToken cancellationToken = default)
    {
        var keepSince = await ReadNewestExcessTimestampAsync(retention.MaxRows, cancellationToken).ConfigureAwait(false) is { } excess
            && excess >= retention.KeepSince
                ? excess.AddMicroseconds(1)
                : retention.KeepSince;

        var removed = 0;
        while (true)
        {
            var removedInBatch = await DeleteBatchBeforeAsync(keepSince, cancellationToken).ConfigureAwait(false);
            removed += removedInBatch;
            if (removedInBatch < PruneBatchSize)
            {
                return removed;
            }
        }
    }

    public async Task<LayerUsageRollup> GetRollupAsync(LayerUsageWindow window, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection.Connection) { EnableErrorBarriers = false };
        batch.BatchCommands.Add(BuildTotals(window));
        batch.BatchCommands.Add(BuildLayerTotals(window));

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var totalRequests = reader.GetInt64(0);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : reader.GetFieldValue<DateTimeOffset>(1);

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var layers = await ReadLayerTotalsAsync(reader, cancellationToken).ConfigureAwait(false);
        return new LayerUsageRollup
        {
            TotalSampledRequests = totalRequests,
            OldestSampleAt = oldest,
            Layers = layers.Count > LayerUsageRollup.MaxLayers ? layers.GetRange(0, LayerUsageRollup.MaxLayers) : layers,
            LayersTruncated = layers.Count > LayerUsageRollup.MaxLayers,
        };
    }

    // Each page takes its own short connection, so a slow export client never holds one.
    public async IAsyncEnumerable<LayerUsageRecord> ReadAsync(
        LayerUsageWindow window,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var after = (Timestamp: window.Since, SampleId: Guid.Empty);
        while (true)
        {
            var page = await ReadPageAsync(after, window.Until, cancellationToken).ConfigureAwait(false);
            foreach (var record in page)
            {
                yield return record;
            }

            if (page.Count < ReadPageSize)
            {
                yield break;
            }

            after = (page[^1].Timestamp, page[^1].SampleId);
        }
    }

    private NpgsqlBatchCommand BuildInsert(LayerUsageRecord record)
    {
        var command = new NpgsqlBatchCommand(
            $"""
            INSERT INTO {_table}
                (recorded_at, sample_id, protocol, operation, service, layer_ids, caller_id, caller_type,
                 status_code, bytes, duration_ms, bbox)
            VALUES
                (@recorded_at, @sample_id, @protocol, @operation, @service, @layer_ids, @caller_id, @caller_type,
                 @status_code, @bytes, @duration_ms, @bbox)
            ON CONFLICT (recorded_at, sample_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("recorded_at", NpgsqlDbType.TimestampTz, record.Timestamp.ToUniversalTime());
        command.Parameters.AddWithValue("sample_id", NpgsqlDbType.Uuid, record.SampleId);
        command.Parameters.AddWithValue("protocol", NpgsqlDbType.Text, record.Protocol);
        command.Parameters.AddWithValue("operation", NpgsqlDbType.Text, record.Operation);
        command.Parameters.AddWithValue("service", NpgsqlDbType.Text, (object?)record.Service ?? DBNull.Value);
        command.Parameters.AddWithValue("layer_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, record.LayerIds.ToArray());
        command.Parameters.AddWithValue("caller_id", NpgsqlDbType.Text, record.CallerId);
        command.Parameters.AddWithValue("caller_type", NpgsqlDbType.Smallint, (short)record.CallerType);
        command.Parameters.AddWithValue("status_code", NpgsqlDbType.Integer, record.StatusCode);
        command.Parameters.AddWithValue("bytes", NpgsqlDbType.Bigint, record.Bytes);
        command.Parameters.AddWithValue("duration_ms", NpgsqlDbType.Double, record.DurationMs);
        command.Parameters.AddWithValue("bbox", NpgsqlDbType.Text, (object?)record.Bbox ?? DBNull.Value);
        return command;
    }

    private async Task<DateTimeOffset?> ReadNewestExcessTimestampAsync(int maxRows, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"SELECT recorded_at FROM {_table} ORDER BY recorded_at DESC, sample_id DESC OFFSET @max_rows LIMIT 1",
            connection.Connection);
        command.Parameters.AddWithValue("max_rows", NpgsqlDbType.Integer, maxRows);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? reader.GetFieldValue<DateTimeOffset>(0)
            : null;
    }

    // Servers prune at the same time; each skips the rows another one is already deleting.
    private async Task<int> DeleteBatchBeforeAsync(DateTimeOffset keepSince, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            WITH expired AS (
                SELECT recorded_at, sample_id FROM {_table}
                WHERE recorded_at < @keep_since
                ORDER BY recorded_at, sample_id
                LIMIT {PruneBatchSize}
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {_table} AS sample
            USING expired
            WHERE sample.recorded_at = expired.recorded_at AND sample.sample_id = expired.sample_id
            """,
            connection.Connection);
        command.Parameters.AddWithValue("keep_since", NpgsqlDbType.TimestampTz, keepSince.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private NpgsqlBatchCommand BuildTotals(LayerUsageWindow window)
        => WithWindow(
            new NpgsqlBatchCommand(
                $"SELECT count(*), min(recorded_at) FROM {_table} WHERE recorded_at BETWEEN @since AND @until"),
            window);

    private NpgsqlBatchCommand BuildLayerTotals(LayerUsageWindow window)
        => WithWindow(
            new NpgsqlBatchCommand(
                $"""
                SELECT min(sample.service), min(layer.id), count(*), count(*) FILTER (WHERE sample.status_code >= 400),
                       sum(sample.bytes)::bigint, sum(sample.duration_ms), max(sample.recorded_at)
                FROM {_table} AS sample CROSS JOIN LATERAL unnest(sample.layer_ids) AS layer(id)
                WHERE sample.recorded_at BETWEEN @since AND @until
                GROUP BY lower(coalesce(sample.service, '')), lower(layer.id)
                ORDER BY count(*) DESC, lower(coalesce(sample.service, '')), lower(layer.id)
                LIMIT {LayerUsageRollup.MaxLayers + 1}
                """),
            window);

    private static NpgsqlBatchCommand WithWindow(NpgsqlBatchCommand command, LayerUsageWindow window)
    {
        command.Parameters.AddWithValue("since", NpgsqlDbType.TimestampTz, window.Since.ToUniversalTime());
        command.Parameters.AddWithValue("until", NpgsqlDbType.TimestampTz, window.Until.ToUniversalTime());
        return command;
    }

    private static async Task<List<LayerUsageRollupEntry>> ReadLayerTotalsAsync(
        NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        var layers = new List<LayerUsageRollupEntry>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            layers.Add(new LayerUsageRollupEntry
            {
                Service = await ReadTextAsync(reader, 0, cancellationToken).ConfigureAwait(false),
                LayerId = reader.GetString(1),
                RequestCount = reader.GetInt64(2),
                ErrorCount = reader.GetInt64(3),
                TotalBytes = reader.GetInt64(4),
                TotalDurationMs = reader.GetDouble(5),
                LastSeenAt = reader.GetFieldValue<DateTimeOffset>(6),
            });
        }

        return layers;
    }

    private async Task<List<LayerUsageRecord>> ReadPageAsync(
        (DateTimeOffset Timestamp, Guid SampleId) after, DateTimeOffset until, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT recorded_at, sample_id, protocol, operation, service, layer_ids, caller_id, caller_type,
                   status_code, bytes, duration_ms, bbox
            FROM {_table}
            WHERE (recorded_at, sample_id) > (@after_at, @after_id) AND recorded_at <= @until
            ORDER BY recorded_at, sample_id
            LIMIT {ReadPageSize}
            """,
            connection.Connection);
        command.Parameters.AddWithValue("after_at", NpgsqlDbType.TimestampTz, after.Timestamp.ToUniversalTime());
        command.Parameters.AddWithValue("after_id", NpgsqlDbType.Uuid, after.SampleId);
        command.Parameters.AddWithValue("until", NpgsqlDbType.TimestampTz, until.ToUniversalTime());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var page = new List<LayerUsageRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            page.Add(await ReadRecordAsync(reader, cancellationToken).ConfigureAwait(false));
        }

        return page;
    }

    private static async Task<LayerUsageRecord> ReadRecordAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
        => new()
        {
            Timestamp = reader.GetFieldValue<DateTimeOffset>(0),
            SampleId = reader.GetGuid(1),
            Protocol = reader.GetString(2),
            Operation = reader.GetString(3),
            Service = await ReadTextAsync(reader, 4, cancellationToken).ConfigureAwait(false),
            LayerIds = reader.GetFieldValue<string[]>(5),
            CallerId = reader.GetString(6),
            CallerType = (AuditActorType)reader.GetInt16(7),
            StatusCode = reader.GetInt32(8),
            Bytes = reader.GetInt64(9),
            DurationMs = reader.GetDouble(10),
            Bbox = await ReadTextAsync(reader, 11, cancellationToken).ConfigureAwait(false),
        };

    private static async Task<string?> ReadTextAsync(NpgsqlDataReader reader, int ordinal, CancellationToken cancellationToken)
        => await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(ordinal);
}
