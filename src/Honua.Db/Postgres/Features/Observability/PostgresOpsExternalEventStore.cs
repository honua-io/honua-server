// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Observability;

internal sealed class PostgresOpsExternalEventStore : IOpsExternalEventStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connections;
    private readonly string _table;
    private readonly string _latestEventOfEachCondition;

    public PostgresOpsExternalEventStore(IAdoNetDatabaseConnectionProvider connections, string? schemaName = null)
    {
        _connections = connections;
        _table = SchemaSearchPath.QualifyTable("ops_external_events", schemaName);
        _latestEventOfEachCondition = $"""
            SELECT DISTINCT ON (body->>'source', body->'resources'->>0) event_id, occurred_at, body FROM {_table}
            WHERE {string.Join(" OR ", OpsLastingCondition.All.Select(ReportsCondition))}
            ORDER BY body->>'source', body->'resources'->>0, occurred_at DESC, event_id
            """;
    }

    private static string ReportsCondition(OpsLastingCondition condition)
    {
        var source = $"body->>'source' = '{condition.Kind.Source}'";
        var detailType = condition.Kind.DetailType is { } type ? $" AND body->>'detail-type' = '{type}'" : "";
        var eventIds = condition.EventIds.Count > 0
            ? $" AND body->'detail'->>'EventID' IN ({string.Join(", ", condition.EventIds.Select(static id => $"'{id}'"))})" : "";
        return $"({source}{detailType}{eventIds})";
    }

    public async Task<OpsExternalEvent> AppendAsync(OpsExternalEvent externalEvent, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {_table} (event_id, occurred_at, body)
            VALUES (@id, @occurred_at, @body)
            ON CONFLICT (event_id) DO UPDATE SET event_id = EXCLUDED.event_id
            RETURNING event_id, occurred_at, body::text;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Text, externalEvent.Id);
        command.Parameters.AddWithValue("occurred_at", NpgsqlDbType.TimestampTz, externalEvent.OccurredAt);
        command.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, externalEvent.Body);
        OpsExternalEvent canonical;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            canonical = new OpsExternalEvent(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2));
        }

        await using var prune = new NpgsqlCommand($"""
            DELETE FROM {_table} WHERE received_at < now() - interval '30 days'
              AND event_id NOT IN (SELECT event_id FROM ({_latestEventOfEachCondition}) AS condition)
            """, connection, transaction);
        await prune.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return canonical;
    }

    public async Task<IReadOnlyList<OpsExternalEvent>> ReadRecentAsync(OpsExternalEventQuery query, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT event_id, occurred_at, body::text FROM {_table}
            WHERE occurred_at >= @since
              AND occurred_at <= COALESCE(@after_at, 'infinity')
              AND (@after_id IS NULL OR occurred_at < @after_at OR event_id > @after_id)
              AND EXISTS (
                  SELECT 1 FROM unnest(@sources, @detail_types) AS kind(source, detail_type)
                  WHERE kind.source = body->>'source'
                    AND (kind.detail_type IS NULL OR kind.detail_type = body->>'detail-type'))
            ORDER BY occurred_at DESC, event_id LIMIT @page_size
            """, connection);
        command.Parameters.AddWithValue("since", NpgsqlDbType.TimestampTz, query.Since);
        command.Parameters.AddWithValue("after_id", NpgsqlDbType.Text, query.After is null ? DBNull.Value : query.After.Id);
        command.Parameters.AddWithValue("after_at", NpgsqlDbType.TimestampTz, query.After is null ? DBNull.Value : query.After.OccurredAt);
        command.Parameters.AddWithValue("sources", NpgsqlDbType.Array | NpgsqlDbType.Text, query.Kinds.Select(static kind => kind.Source).ToArray());
        command.Parameters.AddWithValue("detail_types", NpgsqlDbType.Array | NpgsqlDbType.Text, query.Kinds.Select(static kind => kind.DetailType).ToArray());
        command.Parameters.AddWithValue("page_size", NpgsqlDbType.Integer, query.PageSize);
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OpsExternalEvent>> ReadUnchangedConditionsAsync(DateTimeOffset unchangedSince, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT event_id, occurred_at, body::text FROM ({_latestEventOfEachCondition}) AS condition
            WHERE occurred_at < @unchanged_since
            """, connection);
        command.Parameters.AddWithValue("unchanged_since", NpgsqlDbType.TimestampTz, unchangedSince);
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<OpsExternalEvent>> ReadEventsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var events = new List<OpsExternalEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new OpsExternalEvent(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2)));
        }

        return events;
    }
}
