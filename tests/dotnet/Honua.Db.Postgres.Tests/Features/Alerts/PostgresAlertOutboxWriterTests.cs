// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Alerts;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Alerts;

[Collection("Database")]
public sealed class PostgresAlertOutboxWriterTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task AppendAndEnqueueAsync_PersistsEventAndDispatchTogether()
    {
        await ClearAlertTablesAsync();
        await InsertRuleAsync();

        var writer = new PostgresAlertOutboxWriter(new TestConnectionProvider(fixture.DataSource));
        var envelope = Envelope("dedupe-atomic-1");

        var eventId = await writer.AppendAndEnqueueAsync(
            envelope,
            ImmutableArray.Create(AlertChannelType.Webhook, AlertChannelType.Slack));

        eventId.Should().NotBeNull("the event was newly appended");
        var appendedEventId = eventId is { } id ? id : throw new InvalidOperationException("Expected a non-null event id.");
        (await CountEventsAsync(appendedEventId)).Should().Be(1, "the event row is committed");
        (await CountDispatchForEventAsync(appendedEventId)).Should().Be(2, "one dispatch row per deliverable channel is committed in the same transaction");
    }

    [IntegrationTest]
    public async Task AppendAndEnqueueAsync_WhenDeduplicated_ReturnsNullAndEnqueuesNothing()
    {
        await ClearAlertTablesAsync();
        await InsertRuleAsync();

        var writer = new PostgresAlertOutboxWriter(new TestConnectionProvider(fixture.DataSource));
        var first = await writer.AppendAndEnqueueAsync(Envelope("dedupe-dup"), ImmutableArray.Create(AlertChannelType.Webhook));
        first.Should().NotBeNull();

        // Same dedupe key: the second write must be a no-op that enqueues no additional dispatch.
        var second = await writer.AppendAndEnqueueAsync(Envelope("dedupe-dup"), ImmutableArray.Create(AlertChannelType.Webhook));

        second.Should().BeNull("the event was already appended");
        (await CountDispatchForEventAsync(first!.Value)).Should().Be(1, "the duplicate write enqueues no new dispatch row");
    }

    [IntegrationTest]
    public async Task AppendAndEnqueueAsync_OpsNotice_GetsRecoveryRetryBudget()
    {
        await ClearAlertTablesAsync();
        await InsertRuleAsync();
        var writer = new PostgresAlertOutboxWriter(new TestConnectionProvider(fixture.DataSource));
        var channels = ImmutableArray.Create(AlertChannelType.Email);

        var ops = await writer.AppendAndEnqueueAsync(Envelope("ops:ops-reminders:retry") with { Source = AlertEventSources.Ops }, channels);
        var rule = await writer.AppendAndEnqueueAsync(Envelope("rule-retry"), channels);

        (await MaxAttemptsForEventAsync(ops!.Value)).Should().Be(AlertOutboxCommands.OpsDispatchAttempts,
            "a reminder due during a short channel outage must still be delivered after recovery");
        (await MaxAttemptsForEventAsync(rule!.Value)).Should().Be(AlertOutboxCommands.DefaultDispatchAttempts);
    }

    private async Task<int> MaxAttemptsForEventAsync(long eventId)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT max_attempts FROM honua.alert_dispatch WHERE event_id = @event_id;";
        command.Parameters.AddWithValue("event_id", eventId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static AlertEventEnvelope Envelope(string dedupeKey)
        => new()
        {
            DedupeKey = dedupeKey,
            RuleId = 9101,
            ServiceId = "svc-a",
            LayerId = 1,
            ObjectId = 1,
            TriggerType = AlertTriggerType.Threshold,
            Generation = 1,
            Severity = AlertSeverity.Warning,
            OccurredAt = DateTimeOffset.UtcNow,
            PayloadJson = "{}",
            IncidentStatus = AlertIncidentStatus.Started,
            IncidentDurationMs = 0,
        };

    private async Task InsertRuleAsync()
        => await fixture.ApplyGlobalSeedSqlAsync(
            """
            INSERT INTO honua.alert_rules (
                rule_id, service_id, layer_id, rule_name, trigger_type, conditions,
                cooldown_seconds, severity, edition_required, channels, is_active)
            VALUES (
                9101, 'svc-a', 1, 'rule-9101', 1, '{}'::jsonb,
                0, 'warning', 1, '{}'::text[], TRUE)
            ON CONFLICT (rule_id) DO NOTHING;
            """);

    private async Task<long> CountEventsAsync(long eventId)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM honua.alert_events WHERE event_id = @event_id;";
        command.Parameters.AddWithValue("event_id", eventId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<long> CountDispatchForEventAsync(long eventId)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM honua.alert_dispatch WHERE event_id = @event_id;";
        command.Parameters.AddWithValue("event_id", eventId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ClearAlertTablesAsync()
    {
        await fixture.ApplyGlobalSeedSqlAsync("""
            TRUNCATE TABLE
                honua.alert_dispatch,
                honua.alert_events,
                honua.alert_rules
            RESTART IDENTITY CASCADE;
            """);
    }

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await dataSource.OpenConnectionAsync(cancellationToken);

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            try
            {
                var tx = await conn.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (conn, tx);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}
