// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Honua.Server.Tests.Infrastructure.Telemetry;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AlertDispatchBackgroundServiceTests
{
    [UnitTest]
    public async Task Dispatcher_ClaimInstant_FollowsSharedWallClockWithoutSleeping()
    {
        var time = new ScriptedTimeProvider();
        var seen = new ConcurrentQueue<DateTimeOffset>();
        var store = Substitute.For<IAlertDispatchStore>();
        store.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                seen.Enqueue(call.ArgAt<DateTimeOffset>(1));
                return Array.Empty<AlertDispatchItem>();
            });
        store.GetBacklogAsync(Arg.Any<CancellationToken>()).Returns(new AlertDispatchBacklog
        {
            PendingCount = 0,
            DeadLetteredCount = 0,
        });
        var options = Options.Create(new AlertOptions
        {
            Enabled = true,
            Dispatch = new AlertDispatchOptions
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                InitialBackoff = TimeSpan.FromMilliseconds(10),
                BacklogRefreshInterval = TimeSpan.FromHours(1),
                DeliveredRetention = TimeSpan.Zero,
            },
        });
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddSingleton(Substitute.For<IAlertEventStore>());
        services.AddSingleton(Substitute.For<IAlertLifecycleStore>());
        services.AddAlertChannelGate(options);
        await using var provider = services.BuildServiceProvider();
        using var dispatcher = new AlertDispatchBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(), [], options, TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<AlertDispatchBackgroundService>.Instance, time);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => seen.Contains(time.Wall));
            var jumped = time.Wall.AddHours(4);
            time.Wall = jumped;
            await WaitUntilAsync(() => seen.Contains(jumped));
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private sealed class ScriptedTimeProvider : TimeProvider
    {
        public DateTimeOffset Wall { get; set; } = new(2026, 3, 8, 10, 30, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Wall;
    }

    [UnitTest]
    public async Task Dispatcher_FailedPollRetainsSuccessfulBacklogTime_RecoveryCollectsNewObservation()
    {
        var failing = 0;
        var store = Substitute.For<IAlertDispatchStore>();
        store.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Volatile.Read(ref failing) == 1
                ? throw new InvalidOperationException("isolated telemetry outage")
                : Array.Empty<AlertDispatchItem>());
        store.GetBacklogAsync(Arg.Any<CancellationToken>()).Returns(new AlertDispatchBacklog
        {
            PendingCount = 0,
            DeadLetteredCount = 7,
        });
        var options = Options.Create(new AlertOptions
        {
            Enabled = true,
            Dispatch = new AlertDispatchOptions
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                InitialBackoff = TimeSpan.FromMilliseconds(10),
                BacklogRefreshInterval = TimeSpan.Zero,
                DeliveredRetention = TimeSpan.Zero,
            },
        });
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddSingleton(Substitute.For<IAlertEventStore>());
        services.AddSingleton(Substitute.For<IAlertLifecycleStore>());
        services.AddAlertChannelGate(options);
        await using var provider = services.BuildServiceProvider();
        using var dispatcher = new AlertDispatchBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(), [], options, TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<AlertDispatchBackgroundService>.Instance);
        dispatcher.BacklogObservedAt.Should().BeNull("an uncollected source has no observation timestamp");
        var startedAt = DateTimeOffset.UtcNow;
        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => dispatcher.BacklogObservedAt is not null);
            Volatile.Write(ref failing, 1);
            await WaitUntilAsync(() => dispatcher.IsStoragePollFailing);
            var successfulObservation = dispatcher.BacklogObservedAt;
            successfulObservation.Should().BeOnOrAfter(startedAt);
            dispatcher.LastBacklog!.DeadLetteredCount.Should().Be(7);
            var failedAttempt = dispatcher.LastPollAt;
            await WaitUntilAsync(() => dispatcher.LastPollAt > failedAttempt);
            dispatcher.BacklogObservedAt.Should().Be(successfulObservation,
                "another failed attempt cannot refresh the successfully collected data");
            dispatcher.LastBacklog.DeadLetteredCount.Should().Be(7);

            Volatile.Write(ref failing, 0);
            await WaitUntilAsync(() => !dispatcher.IsStoragePollFailing && dispatcher.BacklogObservedAt > successfulObservation);
            dispatcher.LastBacklog.DeadLetteredCount.Should().Be(7);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    [UnitTest]
    public async Task Dispatcher_SuppressedEvent_IsDeferredNotDelivered_WhileUnsuppressedEventDelivers()
    {
        const long suppressedEventId = 100;
        const long suppressedDispatchId = 1000;
        const long normalEventId = 200;
        const long normalDispatchId = 2000;

        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();

        var batch = new[]
        {
            DispatchItem(suppressedDispatchId, suppressedEventId),
            DispatchItem(normalDispatchId, normalEventId),
        };
        ReturnBatchOnce(dispatchStore, batch);

        eventStore.GetAsync(suppressedEventId, Arg.Any<CancellationToken>()).Returns(Envelope("evt-suppressed"));
        eventStore.GetAsync(normalEventId, Arg.Any<CancellationToken>()).Returns(Envelope("evt-normal"));

        // The suppressed event carries an open suppression window; the normal event has no lifecycle row.
        lifecycleStore.GetAsync(suppressedEventId, Arg.Any<CancellationToken>()).Returns(new AlertEventLifecycle
        {
            EventId = suppressedEventId,
            Status = AlertLifecycleStatus.Suppressed,
            SuppressedUntil = DateTimeOffset.UtcNow.AddHours(1),
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        lifecycleStore.GetAsync(normalEventId, Arg.Any<CancellationToken>()).Returns((AlertEventLifecycle?)null);

        var sink = new RecordingSink();
        await RunDispatcherAsync(dispatchStore, eventStore, lifecycleStore, sink, () => !sink.Delivered.IsEmpty);

        sink.Delivered.Should().ContainSingle().Which.Should().Be(normalEventId, "only the unsuppressed event delivers");
        sink.Delivered.Should().NotContain(suppressedEventId, "a suppressed event must not deliver while suppressed");

        // Suppressed dispatch is deferred (rescheduled), never delivered or dead-lettered — the event stays recorded.
        await dispatchStore.Received().RescheduleAsync(suppressedDispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await dispatchStore.DidNotReceive().MarkDeliveredAsync(suppressedDispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await dispatchStore.Received().MarkDeliveredAsync(normalDispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Dispatcher_WhenChannelCircuitOpen_DefersInsteadOfDelivering()
    {
        const long eventId = 300;
        const long dispatchId = 3000;

        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();

        ReturnBatchOnce(dispatchStore, new[] { DispatchItem(dispatchId, eventId) });
        eventStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns(Envelope("evt"));
        lifecycleStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns((AlertEventLifecycle?)null);

        var sink = new RecordingSink();
        // Trip the breaker open for the webhook channel before the dispatcher runs.
        var options = BuildOptions(circuitThreshold: 1);
        var channelState = new InMemoryAlertChannelDeliveryStateStore();
        await channelState.RecordDeadLetterAsync(
            AlertChannelGateTestServices.CreateBreaker(options, channelState).DeadLetterTrip(AlertChannelType.Webhook)!);

        await RunDispatcherAsync(
            dispatchStore, eventStore, lifecycleStore, sink,
            stopWhen: () => false,
            options: options,
            channelState: channelState,
            settleDelayMs: 400);

        sink.Delivered.Should().BeEmpty("an open channel defers delivery rather than driving it to dead-letter");
        await dispatchStore.Received().RescheduleAsync(dispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await dispatchStore.DidNotReceive().MarkFailedAsync(
            dispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Dispatcher_WhenChannelEditionIsInactive_ReschedulesWithoutConsumingRetryBudget()
    {
        const long eventId = 400;
        const long dispatchId = 4000;

        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();
        var editionPolicy = Substitute.For<IAlertEditionPolicy>();
        editionPolicy.IsChannelAllowed(AlertChannelType.Webhook).Returns(false);
        eventStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns(Envelope("unentitled"));

        ReturnBatchOnce(dispatchStore, new[] { DispatchItem(dispatchId, eventId) });
        var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decisionStartedAt = DateTimeOffset.UtcNow;
        DateTimeOffset? retryAt = null;
        dispatchStore
            .RescheduleAsync(dispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                retryAt = call.ArgAt<DateTimeOffset>(2);
                deferred.TrySetResult();
                return true;
            });

        var sink = new RecordingSink();
        await RunDispatcherAsync(
            dispatchStore,
            eventStore,
            lifecycleStore,
            sink,
            stopWhen: () => deferred.Task.IsCompleted,
            editionPolicy: editionPolicy,
            settleDelayMs: 50);

        sink.Delivered.Should().BeEmpty("an inactive channel entitlement defers delivery until it can become active again");
        await dispatchStore.Received(1).RescheduleAsync(
            dispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        retryAt.Should().NotBeNull();
        retryAt!.Value.Should().BeCloseTo(
            decisionStartedAt.AddMinutes(5),
            TimeSpan.FromSeconds(5),
            "the queue needs a bounded delay rather than an immediate entitlement spin");
        await dispatchStore.DidNotReceive().MarkFailedAsync(
            dispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await dispatchStore.DidNotReceive().MarkDeliveredAsync(
            dispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await lifecycleStore.DidNotReceive().GetAsync(eventId, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Dispatcher_OpsOnlyMode_DeliversOpsNoticeOnUnentitledChannel()
    {
        // A substitute policy denies every channel by default: no alert license at all.
        var unlicensed = Substitute.For<IAlertEditionPolicy>();
        var (sink, dispatchStore) = await RunOpsOnlyAsync(Envelope("ops:deploy:1") with { Source = AlertEventSources.Ops }, unlicensed);

        sink.Delivered.Should().ContainSingle("ops notices reach the operator without the Preview pipeline or an alert license");
        await dispatchStore.DidNotReceive().RescheduleAsync(
            Arg.Any<long>(), Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Dispatcher_OpsOnlyMode_DefersCustomerAlert()
    {
        // Entitled channel: only Alerts:Enabled=false can be what holds the customer alert back.
        var entitled = Substitute.For<IAlertEditionPolicy>();
        entitled.IsChannelAllowed(Arg.Any<AlertChannelType>()).Returns(true);
        var (sink, dispatchStore) = await RunOpsOnlyAsync(Envelope("customer"), entitled);

        sink.Delivered.Should().BeEmpty("customer alerts stay dormant while Alerts:Enabled is off");
        await dispatchStore.Received(1).RescheduleAsync(
            Arg.Any<long>(), Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    private static async Task<(RecordingSink Sink, IAlertDispatchStore DispatchStore)> RunOpsOnlyAsync(AlertEventEnvelope envelope, IAlertEditionPolicy editionPolicy)
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        eventStore.GetAsync(500, Arg.Any<CancellationToken>()).Returns(envelope);
        ReturnBatchOnce(dispatchStore, new[] { DispatchItem(5000, 500) });
        var options = BuildOptions();
        options.Value.Enabled = false;
        options.Value.Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] };

        var sink = new RecordingSink();
        await RunDispatcherAsync(
            dispatchStore,
            eventStore,
            Substitute.For<IAlertLifecycleStore>(),
            sink,
            stopWhen: () => !sink.Delivered.IsEmpty || dispatchStore.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IAlertDispatchStore.RescheduleAsync)),
            editionPolicy: editionPolicy,
            options: options,
            settleDelayMs: 50);
        return (sink, dispatchStore);
    }

    [UnitTest]
    public async Task Dispatcher_NonRetryableFailure_DeadLettersAndCountsTowardTheCircuitInOneStoreCall()
    {
        const long eventId = 500;
        const long dispatchId = 5000;

        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();
        ReturnBatchOnce(dispatchStore, new[] { DispatchItem(dispatchId, eventId) });
        eventStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns(Envelope("evt-dead"));
        lifecycleStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns((AlertEventLifecycle?)null);
        var deadLettered = false;
        dispatchStore.DeadLetterAsync(
                Arg.Is<AlertDeadLetter>(deadLetter => deadLetter.DispatchId == dispatchId
                    && deadLetter.CircuitTrip != null
                    && deadLetter.CircuitTrip.Channel == AlertChannelType.Webhook
                    && deadLetter.CircuitTrip.Threshold == 5),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                deadLettered = true;
                return AlertDeadLetterOutcome.DeadLettered;
            });

        await RunDispatcherAsync(
            dispatchStore, eventStore, lifecycleStore, new RejectingSink(),
            stopWhen: () => Volatile.Read(ref deadLettered),
            settleDelayMs: 100);

        deadLettered.Should().BeTrue("an exhausted delivery is dead-lettered with its circuit trip");
        await dispatchStore.DidNotReceive().MarkFailedAsync(
            dispatchId, Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), true, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    private static void ReturnBatchOnce(IAlertDispatchStore dispatchStore, IReadOnlyList<AlertDispatchItem> batch)
    {
        var served = 0;
        dispatchStore.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Exchange(ref served, 1) == 0
                ? batch
                : Array.Empty<AlertDispatchItem>());
        dispatchStore.GetBacklogAsync(Arg.Any<CancellationToken>())
            .Returns(new AlertDispatchBacklog { PendingCount = 0, DeadLetteredCount = 0 });
        dispatchStore.MarkDeliveredAsync(Arg.Any<long>(), Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);
        dispatchStore.MarkFailedAsync(Arg.Any<long>(), Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        dispatchStore.RescheduleAsync(Arg.Any<long>(), Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);
    }

    private static async Task RunDispatcherAsync(
        IAlertDispatchStore dispatchStore,
        IAlertEventStore eventStore,
        IAlertLifecycleStore lifecycleStore,
        IAlertDeliverySink sink,
        Func<bool> stopWhen,
        IAlertEditionPolicy? editionPolicy = null,
        IOptions<AlertOptions>? options = null,
        IAlertChannelDeliveryStateStore? channelState = null,
        int settleDelayMs = 2000)
    {
        options ??= BuildOptions();

        var services = new ServiceCollection();
        services.AddScoped(_ => dispatchStore);
        services.AddScoped(_ => eventStore);
        services.AddScoped(_ => lifecycleStore);
        if (editionPolicy is not null)
        {
            services.AddScoped<IAlertEditionPolicy>(_ => editionPolicy);
        }
        services.AddAlertChannelGate(options, channelState);
        await using var provider = services.BuildServiceProvider();

        using var dispatcher = new AlertDispatchBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new[] { sink },
            options,
            TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<AlertDispatchBackgroundService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await dispatcher.StartAsync(cts.Token);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!stopWhen() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, cts.Token);
        }

        // Give the loop a moment to settle the (non-)delivery decision when there is nothing to wait on.
        await Task.Delay(settleDelayMs, cts.Token);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    private static IOptions<AlertOptions> BuildOptions(int circuitThreshold = 5)
        => Options.Create(new AlertOptions
        {
            Enabled = true,
            Dispatch = new AlertDispatchOptions
            {
                IdleDelay = TimeSpan.FromMilliseconds(50),
                CircuitBreakerThreshold = circuitThreshold,
                CircuitBreakerCooldown = TimeSpan.FromMinutes(5),
            },
        });

    private static AlertDispatchItem DispatchItem(long dispatchId, long eventId)
        => new()
        {
            DispatchId = dispatchId,
            EventId = eventId,
            ClaimToken = Guid.NewGuid(),
            ChannelType = AlertChannelType.Webhook,
            Status = AlertDispatchStatus.Pending,
            Attempts = 0,
            MaxAttempts = 5,
            NextAttemptAt = DateTimeOffset.UtcNow,
        };

    private static AlertEventEnvelope Envelope(string dedupeKey)
        => new()
        {
            DedupeKey = dedupeKey,
            RuleId = 1,
            ServiceId = "svc",
            LayerId = 1,
            ObjectId = 1,
            TriggerType = AlertTriggerType.Threshold,
            Generation = 1,
            Severity = AlertSeverity.Warning,
            OccurredAt = DateTimeOffset.UtcNow,
        };

    private sealed class RejectingSink : IAlertDeliverySink
    {
        public AlertChannelType ChannelType => AlertChannelType.Webhook;

        public Task<AlertDeliveryResult> DeliverAsync(
            AlertDispatchItem dispatchItem,
            AlertEventEnvelope alertEvent,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AlertDeliveryResult { Succeeded = false, Retryable = false, Error = "rejected" });
    }

    private sealed class RecordingSink : IAlertDeliverySink
    {
        public ConcurrentBag<long> Delivered { get; } = new();

        public AlertChannelType ChannelType => AlertChannelType.Webhook;

        public Task<AlertDeliveryResult> DeliverAsync(
            AlertDispatchItem dispatchItem,
            AlertEventEnvelope alertEvent,
            CancellationToken cancellationToken = default)
        {
            Delivered.Add(dispatchItem.EventId);
            return Task.FromResult(new AlertDeliveryResult { Succeeded = true, Retryable = false });
        }
    }
}
