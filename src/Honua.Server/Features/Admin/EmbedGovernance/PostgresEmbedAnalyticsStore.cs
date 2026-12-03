// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Threading.Channels;
using Honua.ControlPlane;
using Honua.Core.Features.EmbedGovernance.Abstractions;
using Honua.Core.Features.EmbedGovernance.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Admin.EmbedGovernance;

// Embed analytics shared by every task through the system database. Ingest only queues events, so a slow or
// unavailable database never delays or fails an embed request: EmbedAnalyticsWriter writes the queue in batches.
// A full queue drops whole incoming batches and counts them. The retention sweep deletes events older than
// Retention; a usage query reads only that window and gives up after UsageQueryTimeoutSeconds.
internal sealed class PostgresEmbedAnalyticsStore(JobStoreDatabase database) : IEmbedAnalyticsStore, IExpiredRowSweep
{
    internal const int QueueCapacity = 10_000;
    internal const int WriteBatchSize = 500;
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    private const string Unknown = "(unknown)";
    private const int UsageQueryTimeoutSeconds = 15;
    private readonly string _events = database.Table("embed_analytics_events");
    private readonly Channel<EmbedAnalyticsEvent> _queue = Channel.CreateUnbounded<EmbedAnalyticsEvent>(
        new UnboundedChannelOptions { SingleReader = true });
    private int _queued;
    private long _dropped;

    public Task IngestAsync(EmbedAnalyticsEvent analyticsEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(analyticsEvent);
        return IngestBatchAsync([analyticsEvent], cancellationToken);
    }

    public Task IngestBatchAsync(
        IReadOnlyList<EmbedAnalyticsEvent> analyticsEvents,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(analyticsEvents);
        foreach (var analyticsEvent in analyticsEvents)
        {
            ArgumentNullException.ThrowIfNull(analyticsEvent);
        }

        if (!TryReserve(analyticsEvents.Count))
        {
            Interlocked.Add(ref _dropped, analyticsEvents.Count);
            return Task.CompletedTask;
        }

        foreach (var analyticsEvent in analyticsEvents)
        {
            _queue.Writer.TryWrite(analyticsEvent);
        }

        return Task.CompletedTask;
    }

    private bool TryReserve(int count)
    {
        var queued = Volatile.Read(ref _queued);
        while (queued + count <= QueueCapacity)
        {
            var observed = Interlocked.CompareExchange(ref _queued, queued + count, queued);
            if (observed == queued)
            {
                return true;
            }

            queued = observed;
        }

        return false;
    }

    internal ValueTask<bool> WaitForQueuedEventsAsync(CancellationToken cancellationToken)
        => _queue.Reader.WaitToReadAsync(cancellationToken);

    internal bool HasQueuedEvents => Volatile.Read(ref _queued) > 0;

    internal long TakeDroppedCount() => Interlocked.Exchange(ref _dropped, 0);

    // A batch that fails to write is not requeued: analytics are best effort and a retry loop
    // against an unavailable database would only grow the queue.
    internal async Task<int> WriteQueuedAsync(CancellationToken cancellationToken)
    {
        var batch = new List<EmbedAnalyticsEvent>(WriteBatchSize);
        while (batch.Count < WriteBatchSize && _queue.Reader.TryRead(out var analyticsEvent))
        {
            batch.Add(analyticsEvent);
        }

        if (batch.Count == 0)
        {
            return 0;
        }

        Interlocked.Add(ref _queued, -batch.Count);
        await database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var insert = new NpgsqlBatch(connection);
            foreach (var analyticsEvent in batch)
            {
                insert.BatchCommands.Add(CreateInsertCommand(analyticsEvent));
            }

            return await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.NotAfterSend, cancellationToken).ConfigureAwait(false);
        return batch.Count;
    }

    public Task<EmbedUsageReport> QueryAsync(EmbedUsageQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(UsageSql(query.GroupBy), connection)
            {
                CommandTimeout = UsageQueryTimeoutSeconds
            };
            AddQueryParameters(command, query);

            var aggregates = new List<EmbedUsageAggregate>();
            long total = 0;
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var key = query.GroupBy == EmbedUsageDimension.EventType
                    ? ((EmbedAnalyticsEventType)reader.GetInt16(0)).ToString()
                    : reader.GetString(0);
                aggregates.Add(new EmbedUsageAggregate { Key = key, Count = reader.GetInt64(1) });
                total = reader.GetInt64(2);
            }

            return new EmbedUsageReport
            {
                GroupBy = query.GroupBy,
                Total = total,
                Aggregates = aggregates
                    .OrderByDescending(static aggregate => aggregate.Count)
                    .ThenBy(static aggregate => aggregate.Key, StringComparer.Ordinal)
                    .ToList()
                    .AsReadOnly(),
            };
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                DELETE FROM {_events}
                WHERE id IN (
                    SELECT id FROM {_events}
                    WHERE occurred_at < statement_timestamp() - @retention
                    ORDER BY occurred_at
                    LIMIT @batch_size
                    FOR UPDATE SKIP LOCKED)
                """,
                connection);
            command.Parameters.Add(Parameter("retention", NpgsqlDbType.Interval, Retention));
            command.Parameters.Add(Parameter("batch_size", NpgsqlDbType.Integer, batchSize));
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    // The window total is computed before LIMIT, so it counts every matching event even when
    // only the largest MaxAggregates buckets are returned.
    private string UsageSql(EmbedUsageDimension dimension)
    {
        var groupExpression = GroupExpression(dimension);
        return $"""
            SELECT {groupExpression} AS bucket_key,
                   COUNT(*)::bigint AS event_count,
                   (SUM(COUNT(*)) OVER ())::bigint AS total_count
            FROM {_events}
            WHERE (@eventType::smallint IS NULL OR event_type = @eventType)
              AND (@integrationId::text IS NULL OR LOWER(integration_id) = LOWER(@integrationId))
              AND (@tenantId::text IS NULL OR LOWER(tenant_id) = LOWER(@tenantId))
              AND (@origin::text IS NULL OR LOWER(origin) = LOWER(@origin))
              AND (@serviceId::text IS NULL OR LOWER(service_id) = LOWER(@serviceId))
              AND (@layerId::text IS NULL OR LOWER(layer_id) = LOWER(@layerId))
              AND (@fromTime::timestamptz IS NULL OR occurred_at >= @fromTime)
              AND (@toTime::timestamptz IS NULL OR occurred_at < @toTime)
              AND occurred_at >= statement_timestamp() - @retention
            GROUP BY {groupExpression}
            ORDER BY event_count DESC, bucket_key
            LIMIT {EmbedUsageReport.MaxAggregates}
            """;
    }

    private NpgsqlBatchCommand CreateInsertCommand(EmbedAnalyticsEvent analyticsEvent)
    {
        var command = new NpgsqlBatchCommand(
            $"""
            INSERT INTO {_events} (
                event_type, key_id, integration_id, tenant_id, origin,
                service_id, layer_id, deny_reason, occurred_at)
            VALUES (
                @eventType, @keyId, @integrationId, @tenantId, @origin,
                @serviceId, @layerId, @denyReason, @occurredAt)
            """);
        var parameters = command.Parameters;
        parameters.Add(Parameter("eventType", NpgsqlDbType.Smallint, (short)analyticsEvent.EventType));
        parameters.Add(Parameter("keyId", NpgsqlDbType.Uuid, analyticsEvent.KeyId));
        parameters.Add(Parameter("integrationId", NpgsqlDbType.Text, StorableText(analyticsEvent.IntegrationId)));
        parameters.Add(Parameter("tenantId", NpgsqlDbType.Text, StorableText(analyticsEvent.TenantId)));
        parameters.Add(Parameter("origin", NpgsqlDbType.Text, StorableText(analyticsEvent.Origin)));
        parameters.Add(Parameter("serviceId", NpgsqlDbType.Text, StorableText(analyticsEvent.ServiceId)));
        parameters.Add(Parameter("layerId", NpgsqlDbType.Text, StorableText(analyticsEvent.LayerId)));
        parameters.Add(Parameter("denyReason", NpgsqlDbType.Smallint, (short?)analyticsEvent.DenyReason));
        parameters.Add(Parameter("occurredAt", NpgsqlDbType.TimestampTz, analyticsEvent.OccurredAt.ToUniversalTime()));
        return command;
    }

    private static void AddQueryParameters(NpgsqlCommand command, EmbedUsageQuery query)
    {
        var parameters = command.Parameters;
        parameters.Add(Parameter("eventType", NpgsqlDbType.Smallint, (short?)query.EventType));
        parameters.Add(Parameter("integrationId", NpgsqlDbType.Text, FilterValue(query.IntegrationId)));
        parameters.Add(Parameter("tenantId", NpgsqlDbType.Text, FilterValue(query.TenantId)));
        parameters.Add(Parameter("origin", NpgsqlDbType.Text, FilterValue(query.Origin)));
        parameters.Add(Parameter("serviceId", NpgsqlDbType.Text, FilterValue(query.ServiceId)));
        parameters.Add(Parameter("layerId", NpgsqlDbType.Text, FilterValue(query.LayerId)));
        parameters.Add(Parameter("fromTime", NpgsqlDbType.TimestampTz, query.From?.ToUniversalTime()));
        parameters.Add(Parameter("toTime", NpgsqlDbType.TimestampTz, query.To?.ToUniversalTime()));
        parameters.Add(Parameter("retention", NpgsqlDbType.Interval, Retention));
    }

    private static NpgsqlParameter Parameter(string name, NpgsqlDbType type, object? value)
        => new(name, type) { Value = value ?? DBNull.Value };

    // PostgreSQL text cannot hold NUL, and one rejected row would roll back the whole batch.
    private static string? StorableText(string? value) => value?.Replace("\0", string.Empty, StringComparison.Ordinal);

    private static string? FilterValue(string? value) => string.IsNullOrWhiteSpace(value) ? null : StorableText(value);

    private static string GroupExpression(EmbedUsageDimension dimension) => dimension switch
    {
        EmbedUsageDimension.Integration => $"COALESCE(integration_id, '{Unknown}')",
        EmbedUsageDimension.Tenant => $"COALESCE(tenant_id, '{Unknown}')",
        EmbedUsageDimension.Origin => $"COALESCE(origin, '{Unknown}')",
        EmbedUsageDimension.Service => $"COALESCE(service_id, '{Unknown}')",
        EmbedUsageDimension.Layer => $"COALESCE(layer_id, '{Unknown}')",
        _ => "event_type",
    };
}
