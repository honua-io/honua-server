// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.AuditLog;

internal sealed class PostgresAuditLogExporter : IAuditLogExporter
{
    internal const int MaxExportRows = AuditExportLimits.MaxRows;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _table;

    public PostgresAuditLogExporter(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _table = SchemaSearchPath.QualifyTable("audit_log", schemaName);
    }

    public IAsyncEnumerable<AuditEventRecord> ExportAsync(
        AuditExportFilter filter,
        CancellationToken cancellationToken = default)
        => ExportAsync(filter, new AuditExportStatus(), cancellationToken);

    public async Task<bool?> CheckTruncatedAsync(
        AuditExportFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var limit = ClampLimit(filter.Limit);
        var sql = new StringBuilder();
        sql.Append("SELECT EXISTS (SELECT 1 FROM ").Append(_table).Append(" WHERE 1=1");

        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand { Connection = connection };

        AppendFilterClauses(sql, command, filter);
        sql.Append(" ORDER BY audit_id ASC OFFSET @limit LIMIT 1)");
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Bigint, (long)limit);
        command.CommandText = sql.ToString();

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is true;
    }

    public async IAsyncEnumerable<AuditEventRecord> ExportAsync(
        AuditExportFilter filter,
        AuditExportStatus status,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(status);

        var limit = ClampLimit(filter.Limit);

        var sql = new StringBuilder();
        sql.Append("SELECT audit_id, timestamp, event_type, actor, actor_type, resource_type, resource_id, ");
        sql.Append("action, outcome, correlation_id, remote_ip, user_agent, details, actor_agent ");
        sql.Append("FROM ").Append(_table).Append(" WHERE 1=1");

        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand { Connection = connection };

        AppendFilterClauses(sql, command, filter);
        sql.Append(" ORDER BY audit_id ASC LIMIT @limit");
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Bigint, (long)limit + 1);
        command.CommandText = sql.ToString();

        var emitted = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (emitted >= limit)
            {
                status.Truncated = true;
                yield break;
            }

            emitted++;
            yield return ReadAuditRecord(reader);
        }
    }

    private static void AppendFilterClauses(StringBuilder sql, NpgsqlCommand command, AuditExportFilter filter)
    {
        if (filter.From is { } from)
        {
            sql.Append(" AND timestamp >= @from");
            command.Parameters.AddWithValue("from", NpgsqlDbType.TimestampTz, from.ToUniversalTime());
        }

        if (filter.To is { } to)
        {
            sql.Append(" AND timestamp < @to");
            command.Parameters.AddWithValue("to", NpgsqlDbType.TimestampTz, to.ToUniversalTime());
        }

        if (!string.IsNullOrWhiteSpace(filter.Actor))
        {
            sql.Append(" AND actor = @actor");
            command.Parameters.AddWithValue("actor", NpgsqlDbType.Text, filter.Actor);
        }

        if (!string.IsNullOrWhiteSpace(filter.ActorAgent))
        {
            sql.Append(" AND actor_agent = @actor_agent");
            command.Parameters.AddWithValue("actor_agent", NpgsqlDbType.Text, filter.ActorAgent);
        }

        if (filter.HasAgent is { } hasAgent)
        {
            sql.Append(hasAgent ? " AND actor_agent IS NOT NULL" : " AND actor_agent IS NULL");
        }

        if (!string.IsNullOrWhiteSpace(filter.ResourceType))
        {
            sql.Append(" AND resource_type = @resource_type");
            command.Parameters.AddWithValue("resource_type", NpgsqlDbType.Text, filter.ResourceType);
        }

        if (!string.IsNullOrWhiteSpace(filter.Action))
        {
            sql.Append(" AND action = @action");
            command.Parameters.AddWithValue("action", NpgsqlDbType.Text, filter.Action);
        }
    }

    private static AuditEventRecord ReadAuditRecord(NpgsqlDataReader reader) => new()
    {
        AuditId = reader.GetInt64(0),
        Timestamp = reader.GetFieldValue<DateTimeOffset>(1),
        EventType = ParseEnum(reader.GetString(2), AuditEventType.AdminAction),
        Actor = reader.GetString(3),
        ActorType = ParseEnum(reader.GetString(4), AuditActorType.Anonymous),
        ResourceType = reader.GetString(5),
        ResourceId = reader.IsDBNull(6) ? null : reader.GetString(6),
        Action = reader.GetString(7),
        Outcome = ParseEnum(reader.GetString(8), AuditOutcome.Failure),
        CorrelationId = reader.GetString(9),
        RemoteIp = reader.IsDBNull(10) ? null : reader.GetString(10),
        UserAgent = reader.IsDBNull(11) ? null : reader.GetString(11),
        Details = reader.IsDBNull(12) ? string.Empty : reader.GetString(12),
        ActorAgent = reader.IsDBNull(13) ? null : reader.GetString(13),
    };

    internal static int ClampLimit(int? requested)
    {
        if (requested is not { } value || value <= 0)
        {
            return MaxExportRows;
        }

        return Math.Min(MaxExportRows, value);
    }

    private static TEnum ParseEnum<TEnum>(string value, TEnum fallback) where TEnum : struct
        => Enum.TryParse<TEnum>(value, ignoreCase: false, out var parsed) ? parsed : fallback;
}
