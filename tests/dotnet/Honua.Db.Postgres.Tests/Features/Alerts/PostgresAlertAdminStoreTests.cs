// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Alerts;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Alerts;

[Collection("Database")]
public sealed class PostgresAlertAdminStoreTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task GetRuleHealthAsync_UsesCurrentStateForActiveIncidentCount()
    {
        await ClearAlertTablesAsync();

        try
        {
            var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
            var resolvedAt = startedAt.AddMinutes(5);

            await InsertRuleAsync(ruleId: 101, triggerType: 1, conditionsJson: "{}");
            await InsertStateAsync(ruleId: 101, objectId: 1, inside: false, thresholdStateJson: "{}");
            await InsertEventAsync(ruleId: 101, triggerType: 1, incidentStatus: 1, occurredAt: startedAt, objectId: 1);

            await InsertRuleAsync(ruleId: 102, triggerType: 1, conditionsJson: "{}");
            await InsertStateAsync(ruleId: 102, objectId: 2, inside: true, thresholdStateJson: "{}");
            await InsertEventAsync(ruleId: 102, triggerType: 1, incidentStatus: 1, occurredAt: startedAt, objectId: 2);

            await InsertRuleAsync(ruleId: 103, triggerType: 4,
                conditionsJson: """{"field":"speedKmh","operator":">","value":30}""");
            await InsertStateAsync(ruleId: 103, objectId: 3, inside: false,
                thresholdStateJson: """{"breached":false}""");
            await InsertEventAsync(ruleId: 103, triggerType: 4, incidentStatus: 1, occurredAt: startedAt, objectId: 3);
            await InsertEventAsync(ruleId: 103, triggerType: 4, incidentStatus: 3, occurredAt: resolvedAt, objectId: 3);

            await InsertRuleAsync(ruleId: 104, triggerType: 4,
                conditionsJson: """{"field":"speedKmh","operator":">","value":30}""");
            await InsertStateAsync(ruleId: 104, objectId: 4, inside: false,
                thresholdStateJson: """{"breached":true}""");
            await InsertEventAsync(ruleId: 104, triggerType: 4, incidentStatus: 1, occurredAt: startedAt, objectId: 4);

            var store = new PostgresAlertAdminStore(new TestConnectionProvider(fixture.DataSource));

            var resolvedEnter = await store.GetRuleHealthAsync(101, recentTriggerLimit: 10);
            var activeEnter = await store.GetRuleHealthAsync(102, recentTriggerLimit: 10);
            var resolvedThreshold = await store.GetRuleHealthAsync(103, recentTriggerLimit: 10);
            var activeThreshold = await store.GetRuleHealthAsync(104, recentTriggerLimit: 10);

            resolvedEnter.Should().NotBeNull();
            resolvedEnter!.ActiveIncidentCount.Should().Be(0);
            activeEnter.Should().NotBeNull();
            activeEnter!.ActiveIncidentCount.Should().Be(1);
            resolvedThreshold.Should().NotBeNull();
            resolvedThreshold!.ActiveIncidentCount.Should().Be(0);
            resolvedThreshold.RecentTriggerCount.Should().Be(2);
            activeThreshold.Should().NotBeNull();
            activeThreshold!.ActiveIncidentCount.Should().Be(1);
        }
        finally
        {
            await ClearAlertTablesAsync();
        }
    }

    [IntegrationTest]
    public async Task GetRuleHealthAsync_SanitizesDeliveryLastError()
    {
        await ClearAlertTablesAsync();

        try
        {
            await InsertRuleAsync(ruleId: 201, triggerType: 4,
                conditionsJson: """{"field":"speedKmh","operator":">","value":30}""");
            var eventId = await InsertEventAsync(
                ruleId: 201,
                triggerType: 4,
                incidentStatus: 1,
                occurredAt: DateTimeOffset.UtcNow.AddMinutes(-5),
                objectId: 11);
            await InsertDispatchAsync(
                eventId,
                "Webhook failed for https://user:secret@example.test/hook?api_key=super-secret");

            var store = new PostgresAlertAdminStore(new TestConnectionProvider(fixture.DataSource));

            var health = await store.GetRuleHealthAsync(201, recentTriggerLimit: 10);

            health.Should().NotBeNull();
            var channel = health!.DeliveryChannels.Should().ContainSingle().Which;
            channel.FailedCount.Should().Be(1);
            var lastError = channel.LastError;
            lastError.Should().Be(AlertDeliveryErrorSummaries.Failed);
            Assert.DoesNotContain("secret", lastError!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("api_key", lastError!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await ClearAlertTablesAsync();
        }
    }

    [IntegrationTest]
    public async Task UpdateRuleAsync_ResetsStateWhenZoneOrTriggerChanges_AndPreservesOtherwise()
    {
        await ClearAlertTablesAsync();

        try
        {
            await InsertRuleAsync(ruleId: 301, triggerType: 1, conditionsJson: "{}");
            await InsertStateAsync(ruleId: 301, objectId: 1, inside: true, thresholdStateJson: "{}");
            var store = new PostgresAlertAdminStore(new TestConnectionProvider(fixture.DataSource));
            var existing = await store.GetRuleAsync(301);
            existing.Should().NotBeNull();

            _ = await store.UpdateRuleAsync(existing! with { RuleName = "renamed", CooldownSeconds = 30 });
            var preserved = await store.GetRuleHealthAsync(301, recentTriggerLimit: 10);
            preserved!.ActiveIncidentCount.Should().Be(1);

            _ = await store.UpdateRuleAsync(existing with { TriggerType = AlertTriggerType.Dwell });
            var reset = await store.GetRuleHealthAsync(301, recentTriggerLimit: 10);
            reset!.ActiveIncidentCount.Should().Be(0);
            reset.LastEvaluatedAt.Should().BeNull();
        }
        finally
        {
            await ClearAlertTablesAsync();
        }
    }

    [IntegrationTest]
    public async Task UpdateRuleAsync_WhenTheRuleMovesToAnotherZone_ForgetsWhoWasInsideTheOldOne()
    {
        await ClearAlertTablesAsync();

        try
        {
            await InsertRuleAsync(ruleId: 302, triggerType: 1, conditionsJson: "{}");
            await InsertStateAsync(ruleId: 302, objectId: 1, inside: true, thresholdStateJson: "{}");
            var store = new PostgresAlertAdminStore(new TestConnectionProvider(fixture.DataSource));
            var zone = await store.CreateZoneAsync(
                new AlertZoneDefinition { ZoneId = 0, ServiceId = "svc-a", ZoneName = "harbour", IsActive = true });
            var existing = await store.GetRuleAsync(302);

            _ = await store.UpdateRuleAsync(existing! with { ZoneId = zone.ZoneId });

            var health = await store.GetRuleHealthAsync(302, recentTriggerLimit: 10);
            health!.ActiveIncidentCount.Should().Be(0);
        }
        finally
        {
            await ClearAlertTablesAsync();
        }
    }

    // Every literal honua.* mutation (TRUNCATE teardown + INSERT helpers) routes
    // through the shared schema-mutation advisory lock so this parallelized collection
    // serializes its global-schema writes with sibling collections instead of racing the
    // catalog and deadlocking (40P01).
    private async Task ClearAlertTablesAsync()
    {
        await fixture.ApplyGlobalSeedSqlAsync("""
            TRUNCATE TABLE
                honua.alert_dispatch,
                honua.alert_event_lifecycle,
                honua.alert_events,
                honua.alert_state,
                honua.alert_rules,
                honua.alert_zones
            RESTART IDENTITY CASCADE;
            """);
    }

    private async Task InsertRuleAsync(long ruleId, short triggerType, string conditionsJson)
    {
        await fixture.ApplyGlobalSeedSqlAsync(
            """
            INSERT INTO honua.alert_rules (
                rule_id, service_id, layer_id, rule_name, trigger_type, conditions,
                cooldown_seconds, severity, edition_required, channels, is_active)
            VALUES (
                @rule_id, 'svc-a', 1, @rule_name, @trigger_type, @conditions::jsonb,
                0, 'warning', 1, '{}'::text[], TRUE);
            """,
            command =>
            {
                command.Parameters.AddWithValue("rule_id", ruleId);
                command.Parameters.AddWithValue("rule_name", "rule-" + ruleId.ToString(CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("trigger_type", triggerType);
                command.Parameters.AddWithValue("conditions", conditionsJson);
            });
    }

    private async Task InsertStateAsync(long ruleId, long objectId, bool inside, string thresholdStateJson)
    {
        await fixture.ApplyGlobalSeedSqlAsync(
            """
            INSERT INTO honua.alert_state (
                rule_id, layer_id, objectid, inside, entered_at, last_evaluated_at,
                last_alert_at, last_generation, threshold_state)
            VALUES (
                @rule_id, 1, @objectid, @inside, NULL, @last_evaluated_at,
                @last_alert_at, 1, @threshold_state::jsonb);
            """,
            command =>
            {
                command.Parameters.AddWithValue("rule_id", ruleId);
                command.Parameters.AddWithValue("objectid", objectId);
                command.Parameters.AddWithValue("inside", inside);
                command.Parameters.AddWithValue("last_evaluated_at", new DateTimeOffset(2026, 5, 24, 9, 0, 0, TimeSpan.Zero));
                command.Parameters.AddWithValue("last_alert_at", new DateTimeOffset(2026, 5, 24, 9, 1, 0, TimeSpan.Zero));
                command.Parameters.AddWithValue("threshold_state", thresholdStateJson);
            });
    }

    private async Task<long> InsertEventAsync(
        long ruleId,
        short triggerType,
        short incidentStatus,
        DateTimeOffset occurredAt,
        long objectId)
    {
        long eventId = 0;
        await fixture.RunUnderSchemaMutationLockAsync(async () =>
        {
            await using var connection = await fixture.GetConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO honua.alert_events (
                    dedupe_key, rule_id, service_id, layer_id, objectid, trigger_type, generation,
                    severity, occurred_at, payload, incident_status, incident_duration_ms)
                VALUES (
                    @dedupe_key, @rule_id, 'svc-a', 1, @objectid, @trigger_type, 1,
                    'warning', @occurred_at, '{}'::jsonb, @incident_status, 0)
                RETURNING event_id;
                """;
            command.Parameters.AddWithValue("dedupe_key", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("rule_id", ruleId);
            command.Parameters.AddWithValue("objectid", objectId);
            command.Parameters.AddWithValue("trigger_type", triggerType);
            command.Parameters.AddWithValue("occurred_at", occurredAt);
            command.Parameters.AddWithValue("incident_status", incidentStatus);
            var result = await command.ExecuteScalarAsync();
            eventId = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        });
        return eventId;
    }

    private async Task InsertDispatchAsync(long eventId, string lastError)
    {
        await fixture.ApplyGlobalSeedSqlAsync(
            """
            INSERT INTO honua.alert_dispatch (
                event_id, channel_type, status, attempts, max_attempts, next_attempt_at,
                last_attempt_at, last_error)
            VALUES (
                @event_id, 1, 3, 1, 5, now(), now(), @last_error);
            """,
            command =>
            {
                command.Parameters.AddWithValue("event_id", eventId);
                command.Parameters.AddWithValue("last_error", lastError);
            });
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
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}
