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
        var harness = CreateHarness(600, 6000, "hang");
        var failed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.DispatchStore.MarkFailedAsync(
                6000, harness.Item.ClaimToken, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), false, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                failed.TrySetResult(call.ArgAt<string?>(5));
                return true;
            });

        var options = CreateOptions(TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(30));
        await using var provider = harness.BuildProvider();
        using var dispatcher = CreateDispatcher(provider, new HangingWebhookSink(), options);

        await dispatcher.StartAsync(CancellationToken.None);
        var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        error.Should().Be("Alert delivery timed out.");
    }

    [UnitTest]
    public async Task Dispatcher_DuringLongBatch_RenewsClaimsAndUpdatesLastPollAt()
    {
        var harness = CreateHarness(601, 6001, "slow");
        harness.DispatchStore.MarkDeliveredAsync(6001, harness.Item.ClaimToken, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var renewed = new TaskCompletionSource<IReadOnlyCollection<AlertDispatchClaim>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.DispatchStore.RenewClaimsAsync(Arg.Any<IReadOnlyCollection<AlertDispatchClaim>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                renewed.TrySetResult(call.ArgAt<IReadOnlyCollection<AlertDispatchClaim>>(0));
                return 1;
            });

        var releaseDelivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = CreateOptions(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(25));
        await using var provider = harness.BuildProvider();
        using var dispatcher = CreateDispatcher(provider, new DelayedWebhookSink(releaseDelivery.Task), options);

        await dispatcher.StartAsync(CancellationToken.None);
        var claims = await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDelivery.SetResult();
        await dispatcher.StopAsync(CancellationToken.None);

        claims.Should().ContainSingle(c => c.DispatchId == 6001 && c.ClaimToken == harness.Item.ClaimToken);
        dispatcher.LastPollAt.Should().NotBeNull();
    }

    private static AlertOptions CreateOptions(TimeSpan deliveryTimeout, TimeSpan renewalInterval)
    {
        var options = new AlertOptions { Enabled = true };
        options.Dispatch.IdleDelay = TimeSpan.FromMilliseconds(20);
        options.Dispatch.DeliveryTimeout = deliveryTimeout;
        options.Dispatch.ClaimLeaseRenewalInterval = renewalInterval;
        return options;
    }

    private static AlertDispatchBackgroundService CreateDispatcher(
        ServiceProvider provider,
        IAlertDeliverySink sink,
        AlertOptions options)
        => new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            [sink],
            Options.Create(options),
            TestTelemetry.CreateAlertPipelineMetrics(),
            NullLogger<AlertDispatchBackgroundService>.Instance,
            new AdjustableAlertClock());

    private static DispatchTestHarness CreateHarness(long eventId, long dispatchId, string dedupeKey)
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Webhook) with { DispatchId = dispatchId, EventId = eventId };
        var batchReturned = 0;
        dispatchStore.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Exchange(ref batchReturned, 1) == 0 ? [item] : Array.Empty<AlertDispatchItem>());
        eventStore.GetAsync(eventId, Arg.Any<CancellationToken>()).Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: dedupeKey));
        dispatchStore.GetBacklogAsync(Arg.Any<CancellationToken>())
            .Returns(new AlertDispatchBacklog { PendingCount = 0, DeadLetteredCount = 0 });
        return new DispatchTestHarness
        {
            DispatchStore = dispatchStore,
            EventStore = eventStore,
            LifecycleStore = lifecycleStore,
            Item = item
        };
    }

    private sealed class DispatchTestHarness
    {
        public required IAlertDispatchStore DispatchStore { get; init; }

        public required IAlertEventStore EventStore { get; init; }

        public required IAlertLifecycleStore LifecycleStore { get; init; }

        public required AlertDispatchItem Item { get; init; }

        public ServiceProvider BuildProvider()
            => new ServiceCollection()
                .AddSingleton(DispatchStore)
                .AddSingleton(EventStore)
                .AddSingleton(LifecycleStore)
                .AddAlertChannelGate(Options.Create(new AlertOptions()), new InMemoryAlertChannelDeliveryStateStore())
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
