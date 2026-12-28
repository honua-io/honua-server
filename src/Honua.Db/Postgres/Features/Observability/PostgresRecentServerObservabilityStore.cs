// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Observability;

internal sealed class PostgresRecentServerObservabilityStore : IRecentServerObservabilityStore
{
    internal const int PruneBatchSize = 5_000;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _errorsTable;
    private readonly string _slowQueriesTable;

    public PostgresRecentServerObservabilityStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _errorsTable = SchemaSearchPath.QualifyTable("recent_server_errors", schemaName);
        _slowQueriesTable = SchemaSearchPath.QualifyTable("slow_database_queries", schemaName);
    }

    public async Task AppendErrorsAsync(
        IReadOnlyList<RecentServerErrorRecord> errors,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            return;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection.Connection) { EnableErrorBarriers = false };
        foreach (var error in errors)
        {
            batch.BatchCommands.Add(BuildErrorInsert(error));
        }

        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RecentServerErrorRecord>> ListRecentErrorsAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT recorded_at, event_id, instance_id, correlation_id, path, status_code, message,
                   error_type, route_template, protocol, operation, service, layer_ids, exception_type
            FROM {_errorsTable}
            ORDER BY recorded_at DESC, event_id DESC
            LIMIT @limit
            """,
            connection.Connection);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, limit);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<RecentServerErrorRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(await ReadErrorRecordAsync(reader, cancellationToken).ConfigureAwait(false));
        }

        return items;
    }

    public async Task AppendSlowQueriesAsync(
        IReadOnlyList<SlowDatabaseQueryRecord> queries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queries);
        if (queries.Count == 0)
        {
            return;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection.Connection) { EnableErrorBarriers = false };
        foreach (var query in queries)
        {
            batch.BatchCommands.Add(BuildSlowQueryInsert(query));
        }

        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SlowDatabaseQueryRecord>> ListSlowQueriesAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT recorded_at, event_id, instance_id, query_type, duration_ms, row_count, protocol, service, layer_ids
            FROM {_slowQueriesTable}
            ORDER BY recorded_at DESC, event_id DESC
            LIMIT @limit
            """,
            connection.Connection);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, limit);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<SlowDatabaseQueryRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(await ReadSlowQueryRecordAsync(reader, cancellationToken).ConfigureAwait(false));
        }

        return items;
    }

    public async Task<int> PruneAsync(
        RecentServerEventRetention retention,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(retention);
        var removedErrors = await PruneTableAsync(_errorsTable, retention, cancellationToken).ConfigureAwait(false);
        var removedQueries = await PruneTableAsync(_slowQueriesTable, retention, cancellationToken).ConfigureAwait(false);
        return removedErrors + removedQueries;
    }

    private NpgsqlBatchCommand BuildErrorInsert(RecentServerErrorRecord record)
    {
        var command = new NpgsqlBatchCommand(
            $"""
            INSERT INTO {_errorsTable}
                (recorded_at, event_id, instance_id, correlation_id, path, status_code, message,
                 error_type, route_template, protocol, operation, service, layer_ids, exception_type)
            VALUES
                (@recorded_at, @event_id, @instance_id, @correlation_id, @path, @status_code, @message,
                 @error_type, @route_template, @protocol, @operation, @service, @layer_ids, @exception_type)
            ON CONFLICT (recorded_at, event_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("recorded_at", NpgsqlDbType.TimestampTz, record.RecordedAt.ToUniversalTime());
        command.Parameters.AddWithValue("event_id", NpgsqlDbType.Uuid, record.EventId);
        command.Parameters.AddWithValue("instance_id", NpgsqlDbType.Text, record.InstanceId);
        command.Parameters.AddWithValue("correlation_id", NpgsqlDbType.Text, record.CorrelationId);
        command.Parameters.AddWithValue("path", NpgsqlDbType.Text, record.Path);
        command.Parameters.AddWithValue("status_code", NpgsqlDbType.Integer, record.StatusCode);
        command.Parameters.AddWithValue("message", NpgsqlDbType.Text, record.Message);
        command.Parameters.AddWithValue("error_type", NpgsqlDbType.Text, record.ErrorType);
        command.Parameters.AddWithValue("route_template", NpgsqlDbType.Text, record.RouteTemplate);
        command.Parameters.AddWithValue("protocol", NpgsqlDbType.Text, (object?)record.Protocol ?? DBNull.Value);
        command.Parameters.AddWithValue("operation", NpgsqlDbType.Text, (object?)record.Operation ?? DBNull.Value);
        command.Parameters.AddWithValue("service", NpgsqlDbType.Text, (object?)record.Service ?? DBNull.Value);
        command.Parameters.AddWithValue("layer_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, record.LayerIds.ToArray());
        command.Parameters.AddWithValue("exception_type", NpgsqlDbType.Text, (object?)record.ExceptionType ?? DBNull.Value);
        return command;
    }

    private NpgsqlBatchCommand BuildSlowQueryInsert(SlowDatabaseQueryRecord record)
    {
        var command = new NpgsqlBatchCommand(
            $"""
            INSERT INTO {_slowQueriesTable}
                (recorded_at, event_id, instance_id, query_type, duration_ms, row_count, protocol, service, layer_ids)
            VALUES
                (@recorded_at, @event_id, @instance_id, @query_type, @duration_ms, @row_count, @protocol, @service, @layer_ids)
            ON CONFLICT (recorded_at, event_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("recorded_at", NpgsqlDbType.TimestampTz, record.RecordedAt.ToUniversalTime());
        command.Parameters.AddWithValue("event_id", NpgsqlDbType.Uuid, record.EventId);
        command.Parameters.AddWithValue("instance_id", NpgsqlDbType.Text, record.InstanceId);
        command.Parameters.AddWithValue("query_type", NpgsqlDbType.Text, record.QueryType);
        command.Parameters.AddWithValue("duration_ms", NpgsqlDbType.Double, record.DurationMs);
        command.Parameters.Add(new NpgsqlParameter("row_count", NpgsqlDbType.Integer)
        {
            Value = record.RowCount.HasValue ? record.RowCount.Value : DBNull.Value,
        });
        command.Parameters.AddWithValue("protocol", NpgsqlDbType.Text, (object?)record.Protocol ?? DBNull.Value);
        command.Parameters.AddWithValue("service", NpgsqlDbType.Text, (object?)record.Service ?? DBNull.Value);
        command.Parameters.AddWithValue("layer_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, record.LayerIds.ToArray());
        return command;
    }

    private async Task<int> PruneTableAsync(
        string table,
        RecentServerEventRetention retention,
        CancellationToken cancellationToken)
    {
        var excess = await ReadNewestExcessTimestampAsync(table, retention.MaxRowsPerTable, cancellationToken).ConfigureAwait(false);
        var keepSince = excess is { } boundary && boundary >= retention.KeepSince
            ? boundary.AddMicroseconds(1)
            : retention.KeepSince;
        var removed = 0;
        while (true)
        {
            var batchRemoved = await DeleteBatchBeforeAsync(table, keepSince, cancellationToken).ConfigureAwait(false);
            removed += batchRemoved;
            if (batchRemoved < PruneBatchSize)
            {
                return removed;
            }
        }
    }

    private async Task<DateTimeOffset?> ReadNewestExcessTimestampAsync(
        string table,
        int maxRows,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"SELECT recorded_at FROM {table} ORDER BY recorded_at DESC, event_id DESC OFFSET @max_rows LIMIT 1",
            connection.Connection);
        command.Parameters.AddWithValue("max_rows", NpgsqlDbType.Integer, maxRows);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? reader.GetFieldValue<DateTimeOffset>(0)
            : null;
    }

    private async Task<int> DeleteBatchBeforeAsync(
        string table,
        DateTimeOffset keepSince,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            WITH expired AS (
                SELECT recorded_at, event_id FROM {table}
                WHERE recorded_at < @keep_since
                ORDER BY recorded_at, event_id
                LIMIT {PruneBatchSize}
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {table} AS row_target
            USING expired
            WHERE row_target.recorded_at = expired.recorded_at AND row_target.event_id = expired.event_id
            """,
            connection.Connection);
        command.Parameters.AddWithValue("keep_since", NpgsqlDbType.TimestampTz, keepSince.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RecentServerErrorRecord> ReadErrorRecordAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
        => new()
        {
            RecordedAt = reader.GetFieldValue<DateTimeOffset>(0),
            EventId = reader.GetGuid(1),
            InstanceId = reader.GetString(2),
            CorrelationId = reader.GetString(3),
            Path = reader.GetString(4),
            StatusCode = reader.GetInt32(5),
            Message = reader.GetString(6),
            ErrorType = reader.GetString(7),
            RouteTemplate = reader.GetString(8),
            Protocol = await ReadTextAsync(reader, 9, cancellationToken).ConfigureAwait(false),
            Operation = await ReadTextAsync(reader, 10, cancellationToken).ConfigureAwait(false),
            Service = await ReadTextAsync(reader, 11, cancellationToken).ConfigureAwait(false),
            LayerIds = reader.GetFieldValue<string[]>(12),
            ExceptionType = await ReadTextAsync(reader, 13, cancellationToken).ConfigureAwait(false),
        };

    private static async Task<SlowDatabaseQueryRecord> ReadSlowQueryRecordAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
        => new()
        {
            RecordedAt = reader.GetFieldValue<DateTimeOffset>(0),
            EventId = reader.GetGuid(1),
            InstanceId = reader.GetString(2),
            QueryType = reader.GetString(3),
            DurationMs = reader.GetDouble(4),
            RowCount = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt32(5),
            Protocol = await ReadTextAsync(reader, 6, cancellationToken).ConfigureAwait(false),
            Service = await ReadTextAsync(reader, 7, cancellationToken).ConfigureAwait(false),
            LayerIds = reader.GetFieldValue<string[]>(8),
        };

    private static async Task<string?> ReadTextAsync(
        NpgsqlDataReader reader,
        int ordinal,
        CancellationToken cancellationToken)
        => await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(ordinal);
}
