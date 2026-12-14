// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Server.Tests.Infrastructure;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Features.Alerts;

// Each store, limiter, breaker and dispatcher below stands in for one ECS task: they share
// nothing but the database, which is what makes the cap and circuit fleet-wide.
[Protocol(ProtocolNames.Infrastructure)]
[Operation(Operations.ContractTesting)]
[Collection("Database.Alerts")]
public sealed class AlertFleetDeliveryStateTests(PrivateDatabaseFixtureAdapter database)
    : IClassFixture<PrivateDatabaseFixtureAdapter>
{
    private const AlertChannelType Channel = AlertChannelType.Webhook;
    private const int FleetCap = 4;
    private const int QueuedAlerts = 10;
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);

    private readonly AdjustableAlertClock _clock = new() { Now = DateTimeOffset.UtcNow };

    [IntegrationTest]
    public async Task TwoTasks_ShareOneNotificationCap()
    {
        await ResetAsync();
        var options = Configure(FleetCap);
        var tasks = new[] { Limiter(options), Limiter(options) };

        var admitted = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => tasks[i % 2].TryAcquireAsync(Channel, CancellationToken.None)));

        admitted.Count(static ok => ok).Should().Be(FleetCap, "the cap is one budget for the fleet, not one per task");
        _clock.Advance(TimeSpan.FromSeconds(61));
        (await tasks[1].TryAcquireAsync(Channel, CancellationToken.None)).Should().BeTrue("the next window opens for every task");
    }

    [IntegrationTest]
    public async Task TwoTasks_ShareCircuitOpeningSingleProbeAndRecovery()
    {
        await ResetAsync();
        var options = Configure(maxPerMinute: 0);
        var first = Breaker(options);
        var second = Breaker(options);

        (await DeadLetterClaimedDispatchAsync(first)).Should().Be(AlertDeadLetterOutcome.DeadLettered);
        (await DeadLetterClaimedDispatchAsync(first)).Should().Be(AlertDeadLetterOutcome.DeadLettered);
        (await DeadLetterClaimedDispatchAsync(second)).Should().Be(AlertDeadLetterOutcome.CircuitOpened, "the third dead-letter in the fleet reaches the threshold");
        (await first.AdmitDeliveryAsync(Channel, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Denied, "the other task sees the open circuit");

        _clock.Advance(Cooldown);
        var probes = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => (i % 2 == 0 ? first : second).AdmitDeliveryAsync(Channel, CancellationToken.None)));
        probes.Count(static admission => admission == AlertCircuitAdmission.Probe).Should().Be(1, "only one half-open probe is admitted across the fleet");
        probes.Should().NotContain(AlertCircuitAdmission.Closed);

        await first.RecordSuccessAsync(Channel, AlertCircuitAdmission.Closed, CancellationToken.None);
        (await second.IsOpenAsync(Channel, CancellationToken.None)).Should().BeTrue("a delivery admitted before the trip cannot close the circuit");
        await second.RecordSuccessAsync(Channel, AlertCircuitAdmission.Probe, CancellationToken.None);
        (await first.IsOpenAsync(Channel, CancellationToken.None)).Should().BeFalse("a successful probe closes the circuit for every task");
        (await first.AdmitDeliveryAsync(Channel, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Closed);
    }

    [IntegrationTest]
    public async Task TwoDispatchers_DrainBacklogWithinFleetCapAndNoDeadLetters()
    {
        await ResetAsync();
        await SeedDueOpsDispatchesAsync();
        var sink = new CountingSink();
        var options = Configure(FleetCap);
        using var first = Dispatcher(options, sink);
        using var second = Dispatcher(options, sink);
        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);
        var perWindow = new List<int>();
        try
        {
            while (perWindow.Sum() < QueuedAlerts && perWindow.Count < 10)
            {
                await WaitUntilNoDispatchIsDueAsync();
                perWindow.Add(sink.Count - perWindow.Sum());
                _clock.Advance(TimeSpan.FromSeconds(61));
            }
        }
        finally
        {
            await first.StopAsync(CancellationToken.None);
            await second.StopAsync(CancellationToken.None);
        }

        perWindow.Should().Equal([FleetCap, FleetCap, QueuedAlerts - (2 * FleetCap)], "two dispatchers share one cap per window");
        (await CountDispatchesAsync("status = 2")).Should().Be(QueuedAlerts, "capped dispatches are deferred, then delivered");
        (await CountDispatchesAsync("status = 4")).Should().Be(0, "the cap never dead-letters a dispatch");
    }

    [IntegrationTest]
    public async Task DeadLetter_CountsTowardTheCircuitOnlyWhenTheDispatchIsDeadLettered()
    {
        await ResetAsync();
        var breaker = Breaker(Configure(maxPerMinute: 0));

        var lostClaim = await DeadLetterClaimedDispatchAsync(breaker, claimToken: Guid.NewGuid());
        var counted = await DeadLetterClaimedDispatchAsync(breaker);

        lostClaim.Should().Be(AlertDeadLetterOutcome.ClaimLost);
        counted.Should().Be(AlertDeadLetterOutcome.DeadLettered);
        (await CountDispatchesAsync("status = 4")).Should().Be(1, "only the dispatch whose claim held is dead-lettered");
        (await ConsecutiveDeadLettersAsync()).Should().Be(1, "the streak counts the dead-letter written with it and nothing else");
    }

    [IntegrationTheory]
    [InlineData(1, AlertDeadLetterOutcome.CircuitOpened)]
    [InlineData(0, AlertDeadLetterOutcome.DeadLettered)]
    public async Task DeadLetter_AtThresholdOneOrWithCircuitBreakingOff(int threshold, AlertDeadLetterOutcome expected)
    {
        await ResetAsync();
        var breaker = Breaker(Configure(maxPerMinute: 0, circuitThreshold: threshold));

        var outcome = await DeadLetterClaimedDispatchAsync(breaker);

        outcome.Should().Be(expected);
        (await CountDispatchesAsync("status = 4")).Should().Be(1);
        (await ConsecutiveDeadLettersAsync()).Should().Be(0, "an opened circuit restarts the streak, and a disabled one never counts");
        (await breaker.IsOpenAsync(Channel, CancellationToken.None)).Should().Be(expected == AlertDeadLetterOutcome.CircuitOpened);
    }

    private async Task<AlertDeadLetterOutcome> DeadLetterClaimedDispatchAsync(AlertChannelCircuitBreaker breaker, Guid? claimToken = null)
    {
        var claim = Guid.NewGuid();
        await using var seed = database.DataSource.CreateCommand("""
            WITH alert AS (
                INSERT INTO honua.alert_events (dedupe_key, service_id, layer_id, objectid, trigger_type, generation, severity, source)
                VALUES ('dead-letter-' || @claim, 'ops', 0, 1, 1, 1, 'warning', 'ops')
                RETURNING event_id
            )
            INSERT INTO honua.alert_dispatch (event_id, channel_type, next_attempt_at, status, claim_token)
            SELECT event_id, 1, @now, 1, @claim FROM alert
            RETURNING dispatch_id;
            """);
        seed.Parameters.AddWithValue("claim", claim);
        seed.Parameters.AddWithValue("now", _clock.Now);
        var dispatchId = (long)(await seed.ExecuteScalarAsync())!;

        var store = new PostgresAlertDispatchStore(new TestDatabaseConnectionProvider(database.DataSource), NullLogger<PostgresAlertDispatchStore>.Instance);
        return await store.DeadLetterAsync(new AlertDeadLetter
        {
            DispatchId = dispatchId,
            ClaimToken = claimToken ?? claim,
            Channel = Channel,
            AttemptedAt = _clock.Now,
            ErrorMessage = "delivery failed",
            CircuitTrip = breaker.DeadLetterTrip(Channel),
        });
    }

    private async Task<int> ConsecutiveDeadLettersAsync()
    {
        await using var command = database.DataSource.CreateCommand(
            "SELECT COALESCE((SELECT consecutive_dead_letters FROM honua.alert_channel_state WHERE channel_type = 1), 0)");
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private IOptions<AlertOptions> Configure(int maxPerMinute, int circuitThreshold = 3) => Options.Create(new AlertOptions
    {
        Enabled = true,
        Dispatch = new AlertDispatchOptions
        {
            MaxNotificationsPerMinutePerChannel = maxPerMinute,
            CircuitBreakerThreshold = circuitThreshold,
            CircuitBreakerCooldown = Cooldown,
            ClaimBatchSize = 2,
            IdleDelay = TimeSpan.FromMilliseconds(20),
            InitialBackoff = TimeSpan.FromSeconds(30),
        },
    });

    private PostgresAlertChannelDeliveryStateStore SharedStateStore()
        => new(new TestDatabaseConnectionProvider(database.DataSource));

    private AlertNotificationRateLimiter Limiter(IOptions<AlertOptions> options) => new(SharedStateStore(), options, _clock);

    private AlertChannelCircuitBreaker Breaker(IOptions<AlertOptions> options) => new(SharedStateStore(), options, _clock);

    private AlertDispatchBackgroundService Dispatcher(IOptions<AlertOptions> options, CountingSink sink)
    {
        var connections = new TestDatabaseConnectionProvider(database.DataSource);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IAlertDispatchStore>(new PostgresAlertDispatchStore(connections, NullLogger<PostgresAlertDispatchStore>.Instance));
        services.AddSingleton<IAlertEventStore>(new PostgresAlertEventStore(connections));
        services.AddSingleton<IAlertLifecycleStore>(new PostgresAlertLifecycleStore(connections));
        services.AddAlertChannelGate(options, SharedStateStore());
        return new AlertDispatchBackgroundService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            [sink],
            options,
            TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<AlertDispatchBackgroundService>.Instance,
            _clock);
    }

    private async Task ResetAsync()
    {
        var migrationSchema = await database.CreateIsolatedSchemaAsync(nameof(AlertFleetDeliveryStateTests));
        var migration = await database.RunEmbeddedMigrationsUnderLockAsync(migrationSchema, Assembly.GetAssembly(typeof(Program))!);
        migration.Successful.Should().BeTrue(migration.Error?.ToString());
        await database.DropSchemaAsync(migrationSchema);
        await database.ApplyGlobalSeedSqlAsync("""
            TRUNCATE TABLE honua.alert_event_lifecycle, honua.alert_dispatch, honua.alert_events, honua.alert_channel_state
            RESTART IDENTITY CASCADE;
            """);
    }

    private async Task SeedDueOpsDispatchesAsync()
    {
        await using var command = database.DataSource.CreateCommand("""
            INSERT INTO honua.alert_events (dedupe_key, service_id, layer_id, objectid, trigger_type, generation, severity, source)
            SELECT 'fleet-cap-' || n, 'ops', 0, n, 1, n, 'warning', 'ops' FROM generate_series(1, @count) AS n;
            INSERT INTO honua.alert_dispatch (event_id, channel_type, next_attempt_at)
            SELECT event_id, 1, @due FROM honua.alert_events;
            """);
        command.Parameters.AddWithValue("count", QueuedAlerts);
        command.Parameters.AddWithValue("due", _clock.Now.AddSeconds(-1));
        await command.ExecuteNonQueryAsync();
    }

    private async Task WaitUntilNoDispatchIsDueAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await CountDispatchesAsync("status = 1 OR (status IN (0, 3) AND next_attempt_at <= @now)") > 0)
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private async Task<long> CountDispatchesAsync(string predicate)
    {
        await using var command = database.DataSource.CreateCommand($"SELECT count(*) FROM honua.alert_dispatch WHERE {predicate}");
        command.Parameters.AddWithValue("now", _clock.Now);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed class CountingSink : IAlertDeliverySink
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public AlertChannelType ChannelType => Channel;

        public Task<AlertDeliveryResult> DeliverAsync(
            AlertDispatchItem dispatchItem,
            AlertEventEnvelope alertEvent,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return Task.FromResult(new AlertDeliveryResult { Succeeded = true, Retryable = false });
        }
    }
}
