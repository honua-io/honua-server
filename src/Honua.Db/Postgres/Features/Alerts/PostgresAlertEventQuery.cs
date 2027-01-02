// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Alerts;

internal sealed class PostgresAlertEventQuery : IAlertEventQuery
{
    internal const int MinPageSize = 1;
    internal const int MaxPageSize = 200;
    internal const int DefaultPageSize = 50;

    private const string EffectiveLifecycleStatusSql =
        "CASE WHEN l.lifecycle_status = 2 AND l.suppressed_until IS NOT NULL AND l.suppressed_until <= now() " +
        "THEN 0 ELSE COALESCE(l.lifecycle_status, 0) END";

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _selectEvents;

    public PostgresAlertEventQuery(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _selectEvents = $"""
            SELECT e.event_id, e.rule_id, r.rule_name, e.zone_id, e.service_id, e.layer_id, e.objectid,
                   e.trigger_type, e.severity, e.occurred_at, e.incident_status, e.incident_duration_ms,
                   {EffectiveLifecycleStatusSql} AS lifecycle_status,
                   l.acknowledged_at, l.acknowledged_by, l.suppressed_until, l.resolved_at, l.resolved_by,
                   CASE WHEN e.source = 'ops' THEN e.payload::text END AS notice,
                   d.channels, d.statuses, d.delivered_at
            FROM {SchemaSearchPath.QualifyTable("alert_events", schemaName)} e
            LEFT JOIN {SchemaSearchPath.QualifyTable("alert_event_lifecycle", schemaName)} l ON l.event_id = e.event_id
            LEFT JOIN {SchemaSearchPath.QualifyTable("alert_rules", schemaName)} r ON r.rule_id = e.rule_id
            LEFT JOIN LATERAL (
                SELECT array_agg(channel_type ORDER BY dispatch_id) AS channels,
                       array_agg(status ORDER BY dispatch_id) AS statuses,
                       array_agg(delivered_at ORDER BY dispatch_id) AS delivered_at
                FROM {SchemaSearchPath.QualifyTable("alert_dispatch", schemaName)}
                WHERE event_id = e.event_id
            ) d ON TRUE
            """;
    }

    public async Task<AlertEventPage> ListAsync(AlertEventFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var pageSize = ClampPageSize(filter.PageSize);
        var cursor = AlertEventCursor.TryDecode(filter.Cursor);

        var sql = new StringBuilder(_selectEvents);
        sql.Append(" WHERE 1=1");

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand { Connection = connection };

        AppendTimeRangeFilters(filter, sql, command);
        AppendScopeFilters(filter, sql, command);
        AppendRuleFilters(filter, sql, command);
        AppendSeverityFilter(filter, sql, command);
        AppendIncidentFilter(filter, sql, command);
        AppendLifecycleFilter(filter, sql, command);
        AppendCursorPredicate(cursor, sql, command);

        sql.Append(" ORDER BY e.occurred_at DESC, e.event_id DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, pageSize + 1);

        command.CommandText = sql.ToString();

        var rows = new List<AlertEventSummary>(pageSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(MapSummary(reader));
        }

        string? nextCursor = null;
        if (rows.Count > pageSize)
        {
            var lastKept = rows[pageSize - 1];
            rows.RemoveAt(rows.Count - 1);
            nextCursor = AlertEventCursor.Encode(lastKept.OccurredAt, lastKept.EventId);
        }

        return new AlertEventPage
        {
            Items = rows,
            NextCursor = nextCursor
        };
    }

    public async Task<AlertEventSummary?> GetAsync(long eventId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(_selectEvents + " WHERE e.event_id = @event_id", connection);
        command.Parameters.AddWithValue("event_id", NpgsqlDbType.Bigint, eventId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return MapSummary(reader);
    }

    internal static int ClampPageSize(int requested)
    {
        if (requested <= 0)
        {
            return DefaultPageSize;
        }

        return Math.Min(MaxPageSize, Math.Max(MinPageSize, requested));
    }

    // An Ops event has no layer, object or trigger; its row holds zeros, because the columns do not take NULL.
    private static AlertEventSummary MapSummary(NpgsqlDataReader reader)
    {
        var notice = reader.IsDBNull(18) ? null : reader.GetString(18);
        return new AlertEventSummary
        {
            Source = notice is null ? AlertEventSource.Gis : AlertEventSource.Ops,
            NoticeJson = notice,
            Deliveries = MapDeliveries(reader),
            EventId = reader.GetInt64(0),
            RuleId = reader.IsDBNull(1) ? null : reader.GetInt64(1),
            RuleName = reader.IsDBNull(2) ? null : reader.GetString(2),
            ZoneId = reader.IsDBNull(3) ? null : reader.GetInt64(3),
            ServiceId = reader.GetString(4),
            LayerId = notice is null ? reader.GetInt32(5) : null,
            ObjectId = notice is null ? reader.GetInt64(6) : null,
            TriggerType = notice is null ? AlertStoreConversions.ToTriggerType(reader.GetInt16(7)) : null,
            Severity = AlertStoreConversions.ToSeverity(reader.GetString(8)),
            OccurredAt = reader.GetFieldValue<DateTimeOffset>(9),
            IncidentStatus = AlertStoreConversions.ToIncidentStatus(reader.GetInt16(10)),
            IncidentDurationMs = reader.GetInt64(11),
            LifecycleStatus = AlertLifecycleConversions.ToLifecycleStatus(reader.GetInt16(12)),
            AcknowledgedAt = reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            AcknowledgedBy = reader.IsDBNull(14) ? null : reader.GetString(14),
            SuppressedUntil = reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
            ResolvedAt = reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
            ResolvedBy = reader.IsDBNull(17) ? null : reader.GetString(17)
        };
    }

    private static AlertEventDelivery[] MapDeliveries(NpgsqlDataReader reader)
    {
        if (reader.IsDBNull(19))
        {
            return [];
        }

        var statuses = reader.GetFieldValue<short[]>(20);
        var deliveredAt = reader.GetFieldValue<DateTimeOffset?[]>(21);
        return [.. reader.GetFieldValue<short[]>(19).Select((channel, index) => new AlertEventDelivery(
            AlertStoreConversions.ToChannelType(channel),
            AlertStoreConversions.ToDispatchStatus(statuses[index]),
            deliveredAt[index]))];
    }

    private static void AppendTimeRangeFilters(AlertEventFilter filter, StringBuilder sql, NpgsqlCommand command)
    {
        if (filter.From is { } from)
        {
            sql.Append(" AND e.occurred_at >= @from");
            command.Parameters.AddWithValue("from", NpgsqlDbType.TimestampTz, from);
        }

        if (filter.To is { } to)
        {
            sql.Append(" AND e.occurred_at < @to");
            command.Parameters.AddWithValue("to", NpgsqlDbType.TimestampTz, to);
        }
    }

    private static void AppendScopeFilters(AlertEventFilter filter, StringBuilder sql, NpgsqlCommand command)
    {
        if (!string.IsNullOrWhiteSpace(filter.ServiceId))
        {
            sql.Append(" AND e.service_id = @service_id");
            command.Parameters.AddWithValue("service_id", NpgsqlDbType.Text, filter.ServiceId);
        }

        if (filter.LayerId is { } layerId)
        {
            sql.Append(" AND e.layer_id = @layer_id AND e.source IS DISTINCT FROM 'ops'");
            command.Parameters.AddWithValue("layer_id", NpgsqlDbType.Integer, layerId);
        }

        if (filter.ObjectId is { } objectId)
        {
            sql.Append(" AND e.objectid = @object_id AND e.source IS DISTINCT FROM 'ops'");
            command.Parameters.AddWithValue("object_id", NpgsqlDbType.Bigint, objectId);
        }
    }

    internal static void AppendRuleFilters(AlertEventFilter filter, StringBuilder sql, NpgsqlCommand command)
    {
        if (filter.RuleId is { } ruleId)
        {
            sql.Append(" AND e.rule_id = @rule_id");
            command.Parameters.AddWithValue("rule_id", NpgsqlDbType.Bigint, ruleId);
        }

        if (filter.RuleName is { } ruleName)
        {
            sql.Append(" AND LOWER(r.rule_name) = LOWER(@rule_name)");
            command.Parameters.AddWithValue("rule_name", NpgsqlDbType.Text, ruleName);
        }

        if (filter.Source is { } source)
        {
            sql.Append(source == AlertEventSource.Ops
                ? " AND e.source = 'ops'"
                : " AND (e.source IS NULL OR e.source <> 'ops')");
        }
    }

    private static void AppendSeverityFilter(AlertEventFilter filter, StringBuilder sql, NpgsqlCommand command)
    {
        if (filter.Severities is null || filter.Severities.Count == 0)
        {
            return;
        }

        var values = new string[filter.Severities.Count];
        for (var i = 0; i < filter.Severities.Count; i++)
        {
            values[i] = filter.Severities[i].ToDbValue();
        }

        sql.Append(" AND e.severity = ANY(@severities)");
        command.Parameters.AddWithValue("severities", NpgsqlDbType.Array | NpgsqlDbType.Text, values);
    }

    private static void AppendIncidentFilter(AlertEventFilter filter, StringBuilder sql, NpgsqlCommand command)
    {
        if (filter.IncidentStatuses is null || filter.IncidentStatuses.Count == 0)
        {
            return;
        }

        var values = new short[filter.IncidentStatuses.Count];
        for (var i = 0; i < filter.IncidentStatuses.Count; i++)
        {
            values[i] = filter.IncidentStatuses[i].ToDbValue();
        }

        sql.Append(" AND e.incident_status = ANY(@incident_statuses)");
        command.Parameters.AddWithValue("incident_statuses", NpgsqlDbType.Array | NpgsqlDbType.Smallint, values);
    }

    private static void AppendLifecycleFilter(AlertEventFilter filter, StringBuilder sql, NpgsqlCommand command)
    {
        if (filter.LifecycleStatuses is null || filter.LifecycleStatuses.Count == 0)
        {
            return;
        }

        var values = new short[filter.LifecycleStatuses.Count];
        for (var i = 0; i < filter.LifecycleStatuses.Count; i++)
        {
            values[i] = AlertLifecycleConversions.ToDbValue(filter.LifecycleStatuses[i]);
        }

        sql.Append(" AND (").Append(EffectiveLifecycleStatusSql).Append(") = ANY(@lifecycle_statuses)");
        command.Parameters.AddWithValue("lifecycle_statuses", NpgsqlDbType.Array | NpgsqlDbType.Smallint, values);
    }

    private static void AppendCursorPredicate(AlertEventCursor? cursor, StringBuilder sql, NpgsqlCommand command)
    {
        if (cursor is null)
        {
            return;
        }

        sql.Append(" AND (e.occurred_at, e.event_id) < (@cursor_occurred_at, @cursor_event_id)");
        command.Parameters.AddWithValue("cursor_occurred_at", NpgsqlDbType.TimestampTz, cursor.OccurredAt);
        command.Parameters.AddWithValue("cursor_event_id", NpgsqlDbType.Bigint, cursor.EventId);
    }
}

internal sealed record AlertEventCursor(DateTimeOffset OccurredAt, long EventId)
{
    public static string Encode(DateTimeOffset occurredAt, long eventId)
    {
        return PostgresCursorCodec.Encode(occurredAt, eventId.ToString(CultureInfo.InvariantCulture));
    }

    public static AlertEventCursor? TryDecode(string? cursor)
    {
        if (!PostgresCursorCodec.TryDecodeTimestampAndSuffix(cursor, out var occurredAt, out var suffix) ||
            !long.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId))
        {
            return null;
        }

        return new AlertEventCursor(occurredAt, eventId);
    }
}

internal static class AlertLifecycleConversions
{
    public static AlertLifecycleStatus ToLifecycleStatus(short value) => value switch
    {
        0 => AlertLifecycleStatus.Open,
        1 => AlertLifecycleStatus.Acknowledged,
        2 => AlertLifecycleStatus.Suppressed,
        3 => AlertLifecycleStatus.Resolved,
        _ => throw new InvalidOperationException($"Unsupported alert lifecycle status '{value}'.")
    };

    public static short ToDbValue(AlertLifecycleStatus value) => value switch
    {
        AlertLifecycleStatus.Open => 0,
        AlertLifecycleStatus.Acknowledged => 1,
        AlertLifecycleStatus.Suppressed => 2,
        AlertLifecycleStatus.Resolved => 3,
        _ => throw new InvalidOperationException($"Unsupported alert lifecycle status '{value}'.")
    };
}
