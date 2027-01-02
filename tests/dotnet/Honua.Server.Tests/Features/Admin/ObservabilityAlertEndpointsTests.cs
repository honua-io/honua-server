// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class ObservabilityAlertEndpointsTests : IAsyncLifetime
{
    private readonly StubAlertEventQuery _query = new();
    private readonly StubAlertLifecycleStore _lifecycle = new();
    private readonly StubAlertAuditOutbox _outbox = new();
    private readonly CapturingAuditLog _audit = new();
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public ObservabilityAlertEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.AddSingleton<IDatabaseMigrationRunner>(new NoopMigrationRunner());

                services.RemoveAll<IAlertEventQuery>();
                services.RemoveAll<IAlertLifecycleStore>();
                services.RemoveAll<IAlertAuditOutbox>();
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAlertEventQuery>(_query);
                services.AddSingleton<IAlertLifecycleStore>(_lifecycle);
                services.AddSingleton<IAlertAuditOutbox>(_outbox);
                services.AddSingleton<IAuditLog>(_audit);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/alerts")]
    public async Task ListAlerts_ReturnsItemsAndResourceRef()
    {
        _query.Page = new AlertEventPage
        {
            Items = new[]
            {
                NewSummary(eventId: 7, severity: AlertSeverity.Critical, lifecycle: AlertLifecycleStatus.Open)
            }
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/alerts");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("eventId").GetInt64().Should().Be(7);
        items[0].GetProperty("severity").GetString().Should().Be("critical");
        items[0].GetProperty("lifecycleStatus").GetString().Should().Be("open");
        items[0].GetProperty("resourceRef").GetString().Should().Be("alert/7");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/alerts")]
    public async Task ListAlerts_EventsOlderThanFiveMinutes_ReturnsCompleteEvidencePosture()
    {
        var occurredAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var beforeCall = DateTimeOffset.UtcNow.AddSeconds(-1);
        _query.Page = new AlertEventPage
        {
            Items = new[]
            {
                NewSummary(eventId: 71, severity: AlertSeverity.Warning, lifecycle: AlertLifecycleStatus.Open) with
                {
                    OccurredAt = occurredAt,
                }
            }
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/alerts");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var posture = doc.RootElement.GetProperty("evidencePosture");
        posture.GetProperty("status").GetString().Should().Be("complete");
        var source = posture.GetProperty("sources").EnumerateArray().Should().ContainSingle().Subject;
        source.GetProperty("completeness").GetString().Should().Be("complete");
        source.GetProperty("reasonCodes").EnumerateArray().Should().BeEmpty();
        source.GetProperty("observedAt").GetDateTimeOffset().Should().BeOnOrAfter(beforeCall);
        source.GetProperty("coverage").GetProperty("returnedTo").GetDateTimeOffset().Should().Be(occurredAt);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/alerts/{eventId}/acknowledge")]
    public async Task AcknowledgeAlert_RecordsAuditEvidence()
    {
        _query.Page = new AlertEventPage
        {
            Items = new[]
            {
                NewSummary(eventId: 11, severity: AlertSeverity.Warning, lifecycle: AlertLifecycleStatus.Acknowledged)
            }
        };
        _lifecycle.Lifecycle = new AlertEventLifecycle
        {
            EventId = 11,
            Status = AlertLifecycleStatus.Acknowledged,
            AcknowledgedAt = DateTimeOffset.UtcNow,
            AcknowledgedBy = "operator",
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/observability/alerts/11/acknowledge",
            new { note = "watching" });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // The shared AuditLogMiddleware also records an "admin.post" event for the request itself,
        // so assert on the domain-specific alert audit event rather than the total count.
        var alertAudits = _audit.Recorded.Where(e => e.Action.StartsWith("alert.", StringComparison.Ordinal)).ToList();
        alertAudits.Should().ContainSingle();
        alertAudits[0].Action.Should().Be("alert.acknowledge");
        alertAudits[0].ResourceType.Should().Be("alert_event");
        alertAudits[0].ResourceId.Should().Be("11");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/alerts/{eventId}/suppress")]
    public async Task SuppressAlert_RequiresFutureSuppressUntil()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/observability/alerts/4/suppress",
            new { suppressUntil = DateTimeOffset.UtcNow.AddHours(-1) });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // The request is rejected before the domain operation, so no alert.* audit event is recorded
        // (the shared AuditLogMiddleware still records the request-level admin.post event).
        _audit.Recorded.Should().NotContain(e => e.Action.StartsWith("alert.", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/alerts/{eventId}/resolve")]
    public async Task ResolveAlert_ReturnsNotFound_WhenLifecycleMissing()
    {
        // Lifecycle store returns null — event does not exist.
        _lifecycle.Lifecycle = null;

        var response = await _client.PostAsJsonAsync("/api/v1/admin/observability/alerts/999/resolve",
            new { note = (string?)null });
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        // Not found before the domain operation, so no alert.* audit event is recorded (the shared
        // AuditLogMiddleware still records the request-level admin.post event).
        _audit.Recorded.Should().NotContain(e => e.Action.StartsWith("alert.", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/alerts")]
    public async Task ListAlerts_RejectsNumericSeverityFilter()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/alerts?severity=99");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/alerts/{eventId}")]
    public async Task GetSingleAlert_Returns200_WhenFound()
    {
        _query.Page = new AlertEventPage
        {
            Items = new[] { NewSummary(eventId: 13, severity: AlertSeverity.Warning, lifecycle: AlertLifecycleStatus.Open) }
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/alerts/13");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("eventId").GetInt64().Should().Be(13);
        root.GetProperty("ruleId").GetInt64().Should().Be(1);
        root.GetProperty("serviceId").GetString().Should().Be("svc");
        root.GetProperty("layerId").GetInt32().Should().Be(1);
        root.GetProperty("objectId").GetInt64().Should().Be(1);
        root.GetProperty("severity").GetString().Should().Be("warning");
        root.GetProperty("lifecycleStatus").GetString().Should().Be("open");
    }

    private static AlertEventSummary NewSummary(long eventId, AlertSeverity severity, AlertLifecycleStatus lifecycle)
        => new()
        {
            EventId = eventId,
            RuleId = 1,
            ServiceId = "svc",
            LayerId = 1,
            ObjectId = 1,
            TriggerType = AlertTriggerType.Enter,
            Severity = severity,
            OccurredAt = DateTimeOffset.UtcNow,
            IncidentStatus = AlertIncidentStatus.Started,
            IncidentDurationMs = 0,
            LifecycleStatus = lifecycle
        };

    private sealed class StubAlertEventQuery : IAlertEventQuery
    {
        public AlertEventPage Page { get; set; } = new() { Items = Array.Empty<AlertEventSummary>() };

        public Task<AlertEventPage> ListAsync(AlertEventFilter filter, CancellationToken cancellationToken = default)
            => Task.FromResult(Page);

        public Task<AlertEventSummary?> GetAsync(long eventId, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertEventSummary?>(Page.Items.FirstOrDefault(item => item.EventId == eventId));
    }

    private sealed class StubAlertLifecycleStore : IAlertLifecycleStore
    {
        private long _nextOutboxId = 1;

        public AlertEventLifecycle? Lifecycle { get; set; }

        public List<AlertLifecycleCommand> Applied { get; } = new();

        public Task<AlertEventLifecycle?> GetAsync(long eventId, CancellationToken cancellationToken = default)
            => Task.FromResult(Lifecycle);

        public Task<AlertEventLifecycle?> AcknowledgeAsync(long eventId, string actor, string? note,
            DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default)
            => Task.FromResult(Lifecycle);

        public Task<AlertEventLifecycle?> SuppressAsync(long eventId, string actor, DateTimeOffset suppressUntil,
            string? note, DateTimeOffset suppressedAt, CancellationToken cancellationToken = default)
            => Task.FromResult(Lifecycle);

        public Task<AlertEventLifecycle?> ResolveAsync(long eventId, string actor, string? note,
            DateTimeOffset resolvedAt, CancellationToken cancellationToken = default)
            => Task.FromResult(Lifecycle);

        // Mirrors the atomic contract: a mutation always comes back with the
        // durable audit intent that was written alongside it.
        public Task<AlertLifecycleTransition> ApplyAsync(
            AlertLifecycleCommand command, CancellationToken cancellationToken = default)
        {
            Applied.Add(command);
            if (Lifecycle is null)
            {
                return Task.FromResult(new AlertLifecycleTransition { Lifecycle = null });
            }

            return Task.FromResult(new AlertLifecycleTransition
            {
                Lifecycle = Lifecycle,
                Intent = new AlertAuditOutboxEntry
                {
                    OutboxId = _nextOutboxId++,
                    EventId = command.EventId,
                    Action = command.AuditAction,
                    Actor = command.Actor,
                    Note = command.Note,
                    Details = command.Details,
                    CorrelationId = command.CorrelationId,
                    IdempotencyKey = command.IdempotencyKey,
                    OccurredAt = command.OccurredAt,
                }
            });
        }
    }

    private sealed class StubAlertAuditOutbox : IAlertAuditOutbox
    {
        public List<(long OutboxId, string AuditId)> Completed { get; } = new();

        public Task<IReadOnlyList<AlertAuditOutboxEntry>> ListPendingAsync(
            int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AlertAuditOutboxEntry>>(Array.Empty<AlertAuditOutboxEntry>());

        public Task<AlertAuditOutboxEntry?> GetAsync(long outboxId, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertAuditOutboxEntry?>(null);

        public Task<bool> TryClaimAsync(long outboxId, Guid claimToken, DateTimeOffset claimedUntil,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> CompleteAsync(long outboxId, Guid claimToken, string auditId,
            DateTimeOffset completedAt, CancellationToken cancellationToken = default)
        {
            Completed.Add((outboxId, auditId));
            return Task.FromResult(true);
        }

        public Task RecordAttemptFailureAsync(long outboxId, Guid claimToken, string error,
            DateTimeOffset nextAttemptAt, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        public List<AuditEvent> Recorded { get; } = new();

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Recorded.Add(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
    }

    private sealed class NoopMigrationRunner : IDatabaseMigrationRunner
    {
        public Task<DatabaseMigrationPlan> PlanMigrationsAsync(string connectionString,
            System.Reflection.Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationPlan.Succeeded());

        public Task<DatabaseMigrationResult> RunMigrationsAsync(string connectionString,
            System.Reflection.Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationResult.Succeeded());
    }
}

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class ObservabilityAlertEndpointsPostgresTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;
    private string _schema = null!;
    private long _eventId;

    public ObservabilityAlertEndpointsPostgresTests()
    {
        _fixture = new WebAppFixture();
        string? Schema() => _fixture.CurrentSchema;
        _fixture.ConfigureServices(services =>
        {
            services.RemoveAll<IAlertLifecycleStore>();
            services.AddScoped<IAlertLifecycleStore>(sp => new PostgresAlertLifecycleStore(
                sp.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), Schema()));
            services.RemoveAll<IAlertAuditOutbox>();
            services.AddScoped<IAlertAuditOutbox>(sp => new PostgresAlertAuditOutbox(
                sp.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), Schema()));
            services.RemoveAll<IAlertEventQuery>();
            services.AddScoped<IAlertEventQuery>(sp => new PostgresAlertEventQuery(
                sp.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), Schema()));
            services.RemoveAll<IAuditLog>();
            services.AddScoped<IAuditLog>(sp => new PostgresAuditLog(
                sp.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                sp.GetRequiredService<ILogger<PostgresAuditLog>>(),
                Schema()));
        });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
        _schema = _fixture.CurrentSchema!;
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE IF NOT EXISTS "{_schema}".alert_rules (LIKE honua.alert_rules INCLUDING ALL);
            CREATE TABLE IF NOT EXISTS "{_schema}".alert_events (LIKE honua.alert_events INCLUDING ALL);
            CREATE TABLE IF NOT EXISTS "{_schema}".alert_event_lifecycle (LIKE honua.alert_event_lifecycle INCLUDING ALL);
            CREATE TABLE IF NOT EXISTS "{_schema}".alert_dispatch (LIKE honua.alert_dispatch INCLUDING ALL);
            CREATE TABLE IF NOT EXISTS "{_schema}".alert_audit_outbox (LIKE honua.alert_audit_outbox INCLUDING ALL);
            CREATE TABLE IF NOT EXISTS "{_schema}".audit_log (LIKE honua.audit_log INCLUDING ALL);
            """);
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var ruleCmd = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".alert_rules (service_id, layer_id, rule_name, trigger_type, severity)
            VALUES ('suppress-offset', 1, 'suppress offset rule', 1, 'warning') RETURNING rule_id
            """, connection);
        var ruleId = (long)(await ruleCmd.ExecuteScalarAsync())!;
        await using var eventCmd = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".alert_events (dedupe_key, rule_id, service_id, layer_id, objectid, trigger_type, generation, severity)
            VALUES (@dedupe, @rule_id, 'suppress-offset', 1, 7, 1, 1, 'warning') RETURNING event_id
            """, connection);
        eventCmd.Parameters.AddWithValue("dedupe", "suppress-offset-" + Guid.NewGuid().ToString("N"));
        eventCmd.Parameters.AddWithValue("rule_id", ruleId);
        _eventId = (long)(await eventCmd.ExecuteScalarAsync())!;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/alerts/{eventId}/suppress")]
    public async Task SuppressAlert_NonUtcSuppressUntilOffset_ReturnsOkAndPersistsUtc()
    {
        var now = DateTimeOffset.UtcNow.AddHours(2);
        var expectedUtc = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
        var withOffset = expectedUtc.ToOffset(TimeSpan.FromHours(2));
        var json = $"{{\"suppressUntil\":\"{withOffset.ToString("O", CultureInfo.InvariantCulture)}\",\"note\":\"tz offset\"}}";

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync($"/api/v1/admin/observability/alerts/{_eventId}/suppress", content);
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var doc = JsonDocument.Parse(payload);
        doc.RootElement.GetProperty("lifecycleStatus").GetString().Should().Be("suppressed");
        doc.RootElement.GetProperty("suppressedUntil").GetDateTimeOffset().Should().Be(expectedUtc);

        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            $"""SELECT suppressed_until FROM "{_schema}".alert_event_lifecycle WHERE event_id = @event_id""",
            connection);
        cmd.Parameters.AddWithValue("event_id", _eventId);
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        var persisted = reader.GetFieldValue<DateTimeOffset>(0);
        persisted.Should().Be(expectedUtc);
    }
}
