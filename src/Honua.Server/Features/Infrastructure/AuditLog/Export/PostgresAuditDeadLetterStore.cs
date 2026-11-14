// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Infrastructure.AuditLog.Export;

internal sealed class PostgresAuditDeadLetterStore(JobStoreDatabase database) : IAuditDeadLetterStore
{
    private readonly string _table = database.Table("audit_dead_letters");

    public Task StoreAsync(IReadOnlyList<AuditEvent> events, string sinkType, string error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(sinkType);
        var id = Guid.NewGuid();
        var failedAt = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.Serialize(events.ToArray(), AuditDeadLetterJsonContext.Default.AuditEventArray);
        return database.ExecuteAsync(async (connection, token) =>
        {
            // A stable batch id makes retry after an ambiguous connection failure idempotent.
            await using var command = new NpgsqlCommand($"""
                INSERT INTO {_table} (id, sink_type, error, failed_at, events)
                VALUES (@id, @sink, @error, @failed_at, @events)
                ON CONFLICT (id) DO NOTHING
                """, connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("sink", sinkType);
            command.Parameters.AddWithValue("error", error ?? string.Empty);
            command.Parameters.AddWithValue("failed_at", failedAt);
            command.Parameters.AddWithValue("events", NpgsqlDbType.Jsonb, payload);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, ct);
    }

    public Task<IReadOnlyList<DeadLetteredAuditBatch>> ListAsync(CancellationToken ct)
        => database.ExecuteAsync<IReadOnlyList<DeadLetteredAuditBatch>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                SELECT sink_type, error, failed_at, events FROM {_table} ORDER BY failed_at, id
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var batches = new List<DeadLetteredAuditBatch>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                batches.Add(new DeadLetteredAuditBatch
                {
                    SinkType = reader.GetString(0),
                    Error = reader.GetString(1),
                    FailedAt = reader.GetFieldValue<DateTimeOffset>(2),
                    Events = JsonSerializer.Deserialize(reader.GetString(3), AuditDeadLetterJsonContext.Default.AuditEventArray)
                        ?? throw new JsonException("Audit dead-letter events are missing."),
                });
            }
            return batches;
        }, StatementRepeat.SafeToRepeat, ct);
}

[JsonSerializable(typeof(AuditEvent[]))]
internal sealed partial class AuditDeadLetterJsonContext : JsonSerializerContext;
