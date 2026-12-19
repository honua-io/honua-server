// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Abstractions;
using Honua.Server.Features.Realtime;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Realtime;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class RealtimeDispatcherFeatureRetentionTests(DatabaseFixtureAdapter database)
    : IClassFixture<DatabaseFixtureAdapter>
{
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(5);

    [IntegrationTest]
    public async Task DispatchOnceAsync_NonContiguousFeatures_BatchAfterRetentionGap_EmitsRetentionReset()
    {
        var source = new FakeFeatureSource(initialHead: 50, initialOldest: 1);
        var (harness, dispatcher, channel, subscription) = await CreateLiveSubscriberAsync(source);
        await using var _ = harness;
        await using var __ = subscription;

        source.Advance(head: 100, oldest: 81, MakeEvent(81), MakeEvent(82));
        await dispatcher.DispatchOnceAsync(CancellationToken.None);

        var delivery = await ReadNextAsync(channel.Reader);
        var reset = delivery.Should().BeOfType<RealtimeDelivery.Reset>().Subject;
        reset.Reason.Should().Be(RealtimeResetReasons.Retention);
        reset.Head.Should().Be(100);
    }

    [IntegrationTest]
    public async Task DispatchOnceAsync_NonContiguousFeatures_EmptyBatchAfterRetentionGap_EmitsRetentionReset()
    {
        var source = new FakeFeatureSource(initialHead: 50, initialOldest: 1);
        var (harness, dispatcher, channel, subscription) = await CreateLiveSubscriberAsync(source);
        await using var _ = harness;
        await using var __ = subscription;

        source.Advance(head: 100, oldest: 101);
        await dispatcher.DispatchOnceAsync(CancellationToken.None);

        var delivery = await ReadNextAsync(channel.Reader);
        var reset = delivery.Should().BeOfType<RealtimeDelivery.Reset>().Subject;
        reset.Reason.Should().Be(RealtimeResetReasons.Retention);
        reset.Head.Should().Be(100);
    }

    [IntegrationTest]
    public async Task DispatchOnceAsync_NonContiguousFeatures_GapWithoutRetentionLoss_DeliversEventWithoutReset()
    {
        var source = new FakeFeatureSource(initialHead: 50, initialOldest: 1);
        var (harness, dispatcher, channel, subscription) = await CreateLiveSubscriberAsync(source);
        await using var _ = harness;
        await using var __ = subscription;

        source.Advance(head: 100, oldest: 51, MakeEvent(81));
        await dispatcher.DispatchOnceAsync(CancellationToken.None);

        var delivery = await ReadNextAsync(channel.Reader);
        var evt = delivery.Should().BeOfType<RealtimeDelivery.Event>().Subject;
        evt.Value.Sequence.Should().Be(81);
    }

    private async Task<(
        RealtimeLogHarness Harness,
        RealtimeDispatcher Dispatcher,
        Channel<RealtimeDelivery> Channel,
        RealtimeSubscription Subscription)> CreateLiveSubscriberAsync(FakeFeatureSource source)
    {
        var harness = await RealtimeLogHarness.CreateAsync(database);
        var dispatcher = new RealtimeDispatcher(
            harness.Log,
            [source],
            Options.Create(new RealtimeOptions()),
            NullLogger<RealtimeDispatcher>.Instance);
        await dispatcher.InitializeAsync(CancellationToken.None);
        var channel = Channel.CreateUnbounded<RealtimeDelivery>();
        var subscription = (RealtimeSubscription)dispatcher.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.Features, [], null, channel.Writer));
        using var timeout = new CancellationTokenSource(DeliveryTimeout);
        while (!subscription.IsLive)
        {
            await Task.Delay(10, timeout.Token);
        }

        return (harness, dispatcher, channel, subscription);
    }

    private static async Task<RealtimeDelivery> ReadNextAsync(ChannelReader<RealtimeDelivery> reader)
    {
        using var timeout = new CancellationTokenSource(DeliveryTimeout);
        return await reader.ReadAsync(timeout.Token);
    }

    private static RealtimeEvent MakeEvent(long sequence)
        => new(
            RealtimeFamily.Features,
            sequence,
            "0",
            "insert",
            JsonSerializer.SerializeToElement(new { sequence }),
            DateTimeOffset.UtcNow);

    private sealed class FakeFeatureSource(long initialHead, long initialOldest) : IRealtimeFamilySource
    {
        private readonly Lock _gate = new();
        private long _head = initialHead;
        private long _oldest = initialOldest;
        private RealtimeEvent[] _events = [];

        public RealtimeFamily Family => RealtimeFamily.Features;

        public void Advance(long head, long oldest, params RealtimeEvent[] events)
        {
            lock (_gate)
            {
                _head = head;
                _oldest = oldest;
                _events = events;
            }
        }

        public Task<long> ReadHeadAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_head);
            }
        }

        public Task<RealtimeLogWindow> ReadWindowAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(new RealtimeLogWindow(RealtimeFamily.Features, _oldest, _head));
            }
        }

        public Task<IReadOnlyList<RealtimeEvent>> ReadAfterAsync(
            long after,
            IReadOnlyCollection<string>? scopeKeys,
            int limit,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                IReadOnlyList<RealtimeEvent> result = _events
                    .Where(item => item.Sequence > after)
                    .Take(limit)
                    .ToArray();
                return Task.FromResult(result);
            }
        }
    }
}
