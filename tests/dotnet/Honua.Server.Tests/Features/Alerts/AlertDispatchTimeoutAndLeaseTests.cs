// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AlertDispatchTimeoutAndLeaseTests
{
    [UnitTest]
    public async Task Dispatcher_WhenReceiverHangs_TimesOutAsRetryableFailureAndKeepsLoopAlive()
    {
        const long eventId = 600;
        const long dispatchId = 6000;
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Webhook) with { DispatchId = dispatchId, EventId = eventId };
        var batchReturned = 0;
        dispatchStore.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Exchange(ref batchReturned, 1) == 0 ? [item] : Array.Empty<AlertDispatchItem>());
        eventStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "hang"));
        dispatchStore.GetBacklogAsync(Arg.Any<CancellationToken>())
            .Returns(new AlertDispatchBacklog { PendingCount = 0, DeadLetteredCount = 0 });
        var failed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatchStore.MarkFailedAsync(
                dispatchId, item.ClaimToken, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), false, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                failed.TrySetResult(call.ArgAt<string?>(5));
                return true;
            });

        var sink = new HangingWebhookSink();
        var options = new AlertOptions { Enabled = true };
        options.Dispatch.IdleDelay = TimeSpan.FromMilliseconds(20);
        options.Dispatch.DeliveryTimeout = TimeSpan.FromMilliseconds(60);
        options.Dispatch.ClaimLeaseRenewalInterval = TimeSpan.FromSeconds(30);

        await using var provider = BuildProvider(dispatchStore, eventStore, lifecycleStore);
        using var dispatcher = new AlertDispatchBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            [sink],
            Options.Create(options),
            TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<AlertDispatchBackgroundService>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        error.Should().Be("Alert delivery timed out.");
    }

    [UnitTest]
    public async Task Dispatcher_DuringLongBatch_RenewsClaimsAndUpdatesLastPollAt()
    {
        const long eventId = 601;
        const long dispatchId = 6001;
        var clock = new AdjustableAlertClock();
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Webhook) with { DispatchId = dispatchId, EventId = eventId };
        var batchReturned = 0;
        dispatchStore.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Exchange(ref batchReturned, 1) == 0 ? [item] : Array.Empty<AlertDispatchItem>());
        eventStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "slow"));
        dispatchStore.GetBacklogAsync(Arg.Any<CancellationToken>())
            .Returns(new AlertDispatchBacklog { PendingCount = 0, DeadLetteredCount = 0 });
        dispatchStore.MarkDeliveredAsync(dispatchId, item.ClaimToken, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var renewed = new TaskCompletionSource<IReadOnlyCollection<AlertDispatchClaim>>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatchStore.RenewClaimsAsync(Arg.Any<IReadOnlyCollection<AlertDispatchClaim>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                renewed.TrySetResult(call.ArgAt<IReadOnlyCollection<AlertDispatchClaim>>(0));
                return 1;
            });

        var releaseDelivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new DelayedWebhookSink(releaseDelivery.Task);
        var options = new AlertOptions { Enabled = true };
        options.Dispatch.IdleDelay = TimeSpan.FromMilliseconds(20);
        options.Dispatch.DeliveryTimeout = TimeSpan.FromSeconds(5);
        options.Dispatch.ClaimLeaseRenewalInterval = TimeSpan.FromMilliseconds(25);

        await using var provider = BuildProvider(dispatchStore, eventStore, lifecycleStore);
        using var dispatcher = new AlertDispatchBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            [sink],
            Options.Create(options),
            TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<AlertDispatchBackgroundService>.Instance,
            clock);

        await dispatcher.StartAsync(CancellationToken.None);
        var claims = await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDelivery.SetResult();
        await dispatcher.StopAsync(CancellationToken.None);

        claims.Should().ContainSingle(c => c.DispatchId == dispatchId && c.ClaimToken == item.ClaimToken);
        dispatcher.LastPollAt.Should().NotBeNull();
    }

    private static ServiceProvider BuildProvider(
        IAlertDispatchStore dispatchStore,
        IAlertEventStore eventStore,
        IAlertLifecycleStore lifecycleStore)
    {
        var stateStore = new InMemoryAlertChannelDeliveryStateStore();
        return new ServiceCollection()
            .AddSingleton(dispatchStore)
            .AddSingleton(eventStore)
            .AddSingleton(lifecycleStore)
            .AddAlertChannelGate(Options.Create(new AlertOptions()), stateStore)
            .BuildServiceProvider();
    }

    private sealed class HangingWebhookSink : IAlertDeliverySink
    {
        public AlertChannelType ChannelType => AlertChannelType.Webhook;

        public async Task<AlertDeliveryResult> DeliverAsync(
            AlertDispatchItem dispatchItem,
            AlertEventEnvelope alertEvent,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new AlertDeliveryResult { Succeeded = true, Retryable = false };
        }
    }

    private sealed class DelayedWebhookSink(Task gate) : IAlertDeliverySink
    {
        public AlertChannelType ChannelType => AlertChannelType.Webhook;

        public async Task<AlertDeliveryResult> DeliverAsync(
            AlertDispatchItem dispatchItem,
            AlertEventEnvelope alertEvent,
            CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            return new AlertDeliveryResult { Succeeded = true, Retryable = false };
        }
    }
}
