// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Alerts;
using Honua.Infrastructure.Monitoring;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.HealthCheck)]
public sealed class OpsObservabilityEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "ops-observability-admin-key";
    private static readonly DateTimeOffset TestNow = DateTimeOffset.UtcNow;

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;
    private IReadOnlyList<OpsManagedTargetHealthView> _managedTargets = [];

    public OpsObservabilityEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            // The shared test configuration defaults the ops-health rollup sampler OFF for every
            // integration host (it would otherwise add background Postgres load across the whole
            // parallel test fleet). This suite owns the rollup surface, so it opts back in —
            // PostConfigure wins over the config binding — keeping the enabled/hosted sampler path
            // booted by at least one host. The sampler's initial jitter + flush interval keep it from
            // flushing mid-test; the history assertions seed the store directly instead.
            .ConfigureServices(services =>
            {
                services.RemoveAll<IManagedComposeObserver>();
                services.AddSingleton<IManagedComposeObserver>(new TestManagedObserver(() => _managedTargets));
                services.PostConfigure<Honua.Infrastructure.Monitoring.OpsHealthRollupOptions>(
                    options => options.Enabled = true);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(TestNow));
                services.RemoveAll<IAlertDispatchHealth>();
                services.AddSingleton<IAlertDispatchHealth>(new FixedAlertDispatchHealth(
                    new AlertDispatchBacklog
                    {
                        PendingCount = 4,
                        RetryingCount = 2,
                        DeadLetteredCount = 2,
                        OldestItemAt = TestNow.AddMinutes(-10),
                        Channels =
                        [
                            new AlertDispatchChannelBacklog
                            {
                                ChannelType = AlertChannelType.Webhook,
                                IsPaused = false,
                                PendingCount = 2,
                                RetryingCount = 1,
                                DeadLetteredCount = 0,
                                OldestItemAt = TestNow.AddMinutes(-2),
                            },
                            new AlertDispatchChannelBacklog
                            {
                                ChannelType = AlertChannelType.Email,
                                IsPaused = true,
                                PendingCount = 0,
                                RetryingCount = 1,
                                DeadLetteredCount = 2,
                                OldestItemAt = TestNow.AddMinutes(-10),
                            },
                        ],
                    }));
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-health")]
    [Endpoint("GET /api/v1/admin/observability/findings")]
    public async Task GetOpsHealth_ManagedServingServiceDown_ReportsTargetOutageAndRecovery()
    {
        foreach (var state in new[] { "Unhealthy", "Healthy" })
        {
            _managedTargets = [new()
            {
                TargetId = "compose-local", Available = true, Status = state, ObservedAt = TestNow,
                Services = [new() { Name = "honua", Status = state, DurationMs = 0 }]
            }];
            var response = await _client.GetAsync("/api/v1/admin/observability/ops-health");
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var target = Assert.Single(document.RootElement.GetProperty("managedTargets").EnumerateArray());
            Assert.Equal("compose-local", target.GetProperty("targetId").GetString());
            Assert.Equal(state, target.GetProperty("status").GetString());
            if (state == "Unhealthy") Assert.Equal("Unhealthy", document.RootElement.GetProperty("overallStatus").GetString());

            var findingsResponse = await _client.GetAsync(
                "/api/v1/admin/observability/findings?rule=managed-compose-service-unhealthy");
            findingsResponse.EnsureSuccessStatusCode();
            using var findingsDocument = JsonDocument.Parse(await findingsResponse.Content.ReadAsStringAsync());
            var matches = findingsDocument.RootElement.GetProperty("findings").EnumerateArray()
                .Where(finding => finding.GetProperty("subject").TryGetProperty("workloadId", out var workloadId)
                    && workloadId.GetString() == "honua")
                .ToArray();
            if (state == "Unhealthy")
            {
                var finding = Assert.Single(matches);
                Assert.Equal("AdminConfigChange", finding.GetProperty("recommendedAction").GetProperty("kind").GetString());
            }
            else
            {
                Assert.Empty(matches);
            }
        }
    }

    private sealed class TestManagedObserver(Func<IReadOnlyList<OpsManagedTargetHealthView>> read) : IManagedComposeObserver
    {
        public Task<IReadOnlyList<OpsManagedTargetHealthView>> ReadAsync(CancellationToken cancellationToken)
            => Task.FromResult(read());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-health")]
    public async Task GetOpsHealth_WithAdminAuth_ReturnsComposedSnapshot()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/ops-health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        root.TryGetProperty("generatedAt", out _).Should().BeTrue();
        root.GetProperty("overallStatus").GetString().Should().NotBeNullOrWhiteSpace();
        root.GetProperty("health").TryGetProperty("entries", out var entries).Should().BeTrue();
        entries.ValueKind.Should().Be(JsonValueKind.Array);
        root.TryGetProperty("servingLatency", out var latency).Should().BeTrue();
        latency.TryGetProperty("windowSeconds", out _).Should().BeTrue();
        root.GetProperty("geoprocessing").TryGetProperty("totalActive", out _).Should().BeTrue();
        root.TryGetProperty("alertDispatch", out _).Should().BeTrue();
        root.GetProperty("deploy").TryGetProperty("readyForCoordinatedDeploy", out _).Should().BeTrue();
        root.GetProperty("database").TryGetProperty("cacheHitRatio", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Trait("Tier", "Fast")]
    [Endpoint("GET /api/v1/admin/observability/ops-health")]
    public async Task GetOpsHealth_WithMixedChannelHealth_SerializesExactPrivacySafeProjection()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/ops-health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(content);
        var dispatch = json.RootElement.GetProperty("alertDispatch");
        dispatch.EnumerateObject().Select(static property => property.Name).Should().BeEquivalentTo(
            [
                "dispatcherRunning",
                "dispatcherEnabled",
                "storagePollFailing",
                "lastPollAt",
                "backlogObservedAt",
                "pendingCount",
                "deadLetteredCount",
                "retryingCount",
                "oldestItemAgeSeconds",
                "channels",
            ]);
        dispatch.GetProperty("pendingCount").GetInt64().Should().Be(4);
        dispatch.GetProperty("backlogObservedAt").GetDateTimeOffset().Should().Be(TestNow);
        dispatch.GetProperty("retryingCount").GetInt64().Should().Be(2);
        dispatch.GetProperty("deadLetteredCount").GetInt64().Should().Be(2);
        dispatch.GetProperty("oldestItemAgeSeconds").GetInt64().Should().Be(600);

        var channels = dispatch.GetProperty("channels");
        channels.GetArrayLength().Should().Be(2);
        AssertChannel(channels[0], "webhook", paused: false, pending: 2, retrying: 1, deadLettered: 0, oldestAge: 120);
        AssertChannel(channels[1], "email", paused: true, pending: 0, retrying: 1, deadLettered: 2, oldestAge: 600);

        foreach (var forbiddenProperty in new[] { "destination", "payload", "error", "credential", "secret" })
        {
            content.Contains($"\"{forbiddenProperty}\"", StringComparison.OrdinalIgnoreCase).Should().BeFalse();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-health")]
    public async Task GetOpsHealth_WithoutAdminAuth_IsUnauthorized()
    {
        using var anonymous = _fixture.CreateClient();

        var response = await anonymous.GetAsync("/api/v1/admin/observability/ops-health");

        // The admin policy names the ApiKey scheme, so an unauthenticated caller is challenged:
        // exactly 401, never 403 (which would mean authenticated-but-unprivileged).
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Nothing is disclosed. The paired success case above reads a populated dispatch
        // backlog off this same host, so these markers would be present on a leak.
        var body = await response.Content.ReadAsStringAsync();
        foreach (var marker in new[] { "alertDispatch", "channels", "pendingCount", "deadLetteredCount", "webhook" })
        {
            body.Should().NotContain(marker, $"an unauthenticated caller must not see '{marker}'");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-health/history")]
    public async Task GetOpsHealthHistory_WithAdminAuth_ReturnsClusterAggregatedSeries()
    {
        // Seed one persisted flush through the app's rollup store (when the Postgres store is registered)
        // so the read path returns a non-empty series including the GP queue breakdown.
        await SeedRollupSampleAsync();

        var response = await _client.GetAsync("/api/v1/admin/observability/ops-health/history?window=1h&resolution=1m");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        root.GetProperty("resolution").GetString().Should().Be("1m");
        root.GetProperty("perReplica").GetBoolean().Should().BeFalse();
        root.GetProperty("windowSeconds").GetDouble().Should().BeGreaterThan(0);
        root.GetProperty("latency").ValueKind.Should().Be(JsonValueKind.Array);
        var vitals = root.GetProperty("vitals");
        vitals.ValueKind.Should().Be(JsonValueKind.Array);
        vitals.GetArrayLength().Should().BeGreaterThan(0);
        var point = vitals[0];
        point.GetProperty("gpQueueTotal").GetInt32().Should().Be(4);
        var breakdown = point.GetProperty("gpQueueBreakdown");
        breakdown.ValueKind.Should().Be(JsonValueKind.Object);
        breakdown.GetProperty("Queued|local").GetInt32().Should().Be(3);
        breakdown.GetProperty("Running|local").GetInt32().Should().Be(1);
    }

    private async Task SeedRollupSampleAsync()
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOpsHealthRollupStore>();
        await store.WriteSampleAsync(new OpsHealthRollupSample
        {
            ReplicaId = "test-replica",
            CapturedAt = DateTimeOffset.UtcNow,
            Latency = [],
            Vitals = new OpsHealthVitalsPoint
            {
                OverallStatus = "Healthy",
                GpQueueTotal = 4,
                GpQueueBreakdown = new Dictionary<string, int>
                {
                    ["Queued|local"] = 3,
                    ["Running|local"] = 1,
                },
                DbActiveConnections = 2,
                CacheHitRatio = 0.9,
                ErrorRate = 0.0,
            },
        });
    }

    private static void AssertChannel(
        JsonElement channel,
        string name,
        bool paused,
        long pending,
        long retrying,
        long deadLettered,
        long oldestAge)
    {
        channel.EnumerateObject().Select(static property => property.Name).Should().BeEquivalentTo(
            ["channel", "paused", "pendingCount", "retryingCount", "deadLetteredCount", "oldestItemAgeSeconds"]);
        channel.GetProperty("channel").GetString().Should().Be(name);
        channel.GetProperty("paused").GetBoolean().Should().Be(paused);
        channel.GetProperty("pendingCount").GetInt64().Should().Be(pending);
        channel.GetProperty("retryingCount").GetInt64().Should().Be(retrying);
        channel.GetProperty("deadLetteredCount").GetInt64().Should().Be(deadLettered);
        channel.GetProperty("oldestItemAgeSeconds").GetInt64().Should().Be(oldestAge);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-health/history")]
    public async Task GetOpsHealthHistory_WithInvalidResolution_Returns400()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/ops-health/history?resolution=13m");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-health/history")]
    public async Task GetOpsHealthHistory_WithoutAdminAuth_IsUnauthorized()
    {
        // Persist a sample so the series an admin can read is non-empty: the denial has to
        // withhold real data, not an empty surface.
        await SeedRollupSampleAsync();

        using var anonymous = _fixture.CreateClient();

        var response = await anonymous.GetAsync("/api/v1/admin/observability/ops-health/history?window=1h&resolution=1m");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var body = await response.Content.ReadAsStringAsync();
        foreach (var marker in new[] { "vitals", "gpQueueTotal", "gpQueueBreakdown", "test-replica", "cacheHitRatio" })
        {
            body.Should().NotContain(marker, $"an unauthenticated caller must not see '{marker}'");
        }

        // The admin principal still gets the series, so this is a refusal of the caller and
        // not an endpoint broken for everyone.
        var adminResponse = await _client.GetAsync("/api/v1/admin/observability/ops-health/history?window=1h&resolution=1m");
        adminResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var adminJson = JsonDocument.Parse(await adminResponse.Content.ReadAsStringAsync());
        adminJson.RootElement.GetProperty("vitals").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/findings")]
    public async Task GetFindings_WithAdminAuth_ReturnsFindingsEnvelope()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/findings");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.TryGetProperty("generatedAt", out _).Should().BeTrue();
        json.RootElement.GetProperty("findings").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/findings")]
    public async Task GetFindings_WithoutAdminAuth_IsUnauthorized()
    {
        using var anonymous = _fixture.CreateClient();

        var response = await anonymous.GetAsync("/api/v1/admin/observability/findings");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // The findings envelope that the paired success case reads must not appear here.
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("generatedAt");
        body.Should().NotContain("\"findings\"");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/findings/{findingId}/acknowledge")]
    [Endpoint("GET /api/v1/admin/observability/findings")]
    public async Task AcknowledgeFinding_OpenWarning_IsRecordedOnTheFindingsList()
    {
        _managedTargets = [new()
        {
            TargetId = "compose-local", Available = true, Status = "Unhealthy", ObservedAt = TestNow,
            Services = [new() { Name = "honua", Status = "Unhealthy", DurationMs = 0 }]
        }];
        const string findingsUrl = "/api/v1/admin/observability/findings?rule=managed-compose-service-unhealthy";
        var findingId = (await ReadFindingsAsync(findingsUrl)).GetProperty("findings")[0].GetProperty("id").GetString();

        var unknown = await _client.PostAsync("/api/v1/admin/observability/findings/does-not-exist/acknowledge", content: null);
        var acknowledged = await _client.PostAsync($"/api/v1/admin/observability/findings/{findingId}/acknowledge", content: null);

        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        acknowledged.StatusCode.Should().Be(HttpStatusCode.OK, await acknowledged.Content.ReadAsStringAsync());
        var listed = (await ReadFindingsAsync(findingsUrl)).GetProperty("findings")[0];
        listed.GetProperty("acknowledgedBy").GetString().Should().NotBeNullOrWhiteSpace();
        listed.TryGetProperty("acknowledgedAt", out _).Should().BeTrue();
    }

    private async Task<JsonElement> ReadFindingsAsync(string url)
    {
        var response = await _client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/findings/{findingId}/propose")]
    public async Task ProposeFinding_UnknownId_Returns404()
    {
        var response = await _client.PostAsync(
            "/api/v1/admin/observability/findings/does-not-exist/propose",
            content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/findings/{findingId}/propose")]
    public async Task ProposeFinding_WithoutAdminAuth_IsUnauthorized()
    {
        using var anonymous = _fixture.CreateClient();

        var response = await anonymous.PostAsync(
            "/api/v1/admin/observability/findings/does-not-exist/propose",
            content: null);

        // The gate runs before the lookup, so the anonymous caller gets 401 — and specifically
        // NOT the 404 the admin principal gets for the same id (ProposeFinding_UnknownId_Returns404).
        // A 404 here would mean the denial leaked finding existence.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Nothing is disclosed. The problem+json legitimately echoes the caller's own request
        // path in "instance", so the disclosure test is that no proposal or finding payload
        // comes back — the caller learns nothing it did not already supply.
        var body = await response.Content.ReadAsStringAsync();
        foreach (var marker in new[] { "proposalId", "\"proposal\"", "\"finding\"", "\"severity\"" })
        {
            body.Should().NotContain(marker, $"an unauthenticated caller must not see '{marker}'");
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/observability/autonomy/settings")]
    public async Task SetAutonomySettings_StoreNpgsqlFailureWithoutWriter_Returns503AndLogsException()
    {
        using var logs = new LogEventCapture();
        var store = Substitute.For<IOpsAutonomyPolicyStore>();
        store.SetSettingsAsync(Arg.Any<OpsAutonomySettings>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OpsAutonomySettings>(new NpgsqlException("autonomy store offline")));

        var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureServices(services =>
            {
                services.RemoveAll<OpsAutonomySettingsWriter>();
                services.RemoveAll<IOpsAutonomyPolicyStore>();
                services.AddSingleton(store);
                services.AddSingleton<ILoggerProvider>(logs);
            });
        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();
            using var response = await client.PutAsJsonAsync(
                "/api/v1/admin/observability/autonomy/settings", new { killSwitchEnabled = true });

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("autonomy store offline");
            await logs.AssertCauseLoggedOnceAsync(response, "autonomy store offline");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/observability/autonomy/settings")]
    public async Task SetAutonomySettings_WriterWatchdogFailure_Returns503AndLogsException()
    {
        using var logs = new LogEventCapture();
        var store = new InMemoryOpsAutonomyPolicyStore();
        var watchdog = Substitute.For<IOpsWatchdogKillSwitch>();
        watchdog.SuspendAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("watchdog stop failed")));

        var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureServices(services =>
            {
                services.RemoveAll<IOpsAutonomyPolicyStore>();
                services.RemoveAll<IOpsWatchdogKillSwitch>();
                services.RemoveAll<OpsAutonomySettingsWriter>();
                services.AddSingleton(store);
                services.AddSingleton<IOpsAutonomyPolicyStore>(sp => sp.GetRequiredService<InMemoryOpsAutonomyPolicyStore>());
                services.AddSingleton(watchdog);
                services.AddSingleton<OpsAutonomySettingsWriter>();
                services.AddSingleton<ILoggerProvider>(logs);
            });
        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();
            using var response = await client.PutAsJsonAsync(
                "/api/v1/admin/observability/autonomy/settings", new { killSwitchEnabled = true });

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("watchdog stop failed");
            await logs.AssertCauseLoggedOnceAsync(response, "watchdog stop failed");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private sealed class FixedAlertDispatchHealth(AlertDispatchBacklog backlog) : IAlertDispatchHealth
    {
        public bool IsDispatcherRunning => true;

        public bool IsDispatcherEnabled => true;

        public DateTimeOffset? LastPollAt => TestNow;

        // Legacy separate reads deliberately differ, so the endpoint must use the atomic pair.
        public DateTimeOffset? BacklogObservedAt => TestNow.AddHours(1);

        public Honua.Alerts.AlertDispatchObservation? LastObservation => new(backlog, TestNow);

        public AlertDispatchBacklog? LastBacklog => backlog;

        public bool IsStoragePollFailing => false;

        public Task<AlertDispatchBacklog> RefreshBacklogAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(backlog);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.HealthCheck)]
public sealed class CommunityOpsHealthEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "community-ops-health-key";
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public CommunityOpsHealthEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_GRANT_EDITION", "Community");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Trait("Tier", "Fast")]
    [Endpoint("GET /api/v1/admin/observability/ops-health")]
    public async Task GetOpsHealth_WithCommunityEdition_DoesNotReturnServerError()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/ops-health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
