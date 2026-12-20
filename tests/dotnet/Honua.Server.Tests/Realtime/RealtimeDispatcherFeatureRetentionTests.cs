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
using NSubstitute;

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
        var (harness, dispatcher, channel, subscription) = await CreateLiveSubscriberAsync(source.Instance);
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
        var (harness, dispatcher, channel, subscription) = await CreateLiveSubscriberAsync(source.Instance);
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
        var (harness, dispatcher, channel, subscription) = await CreateLiveSubscriberAsync(source.Instance);
        await using var _ = harness;
        await using var __ = subscription;

        source.Advance(head: 100, oldest: 51, MakeEvent(81));
        await dispatcher.DispatchOnceAsync(CancellationToken.None);

        var delivery = await ReadNextAsync(channel.Reader);
        var evt = delivery.Should().BeOfType<RealtimeDelivery.Event>().Subject;
        evt.Value.Sequence.Should().Be(81);
    }

    [IntegrationTest]
    public async Task DispatchOnceAsync_NonContiguousFeatures_RetentionGapUsesOldestBoundary()
    {
        var source = new FakeFeatureSource(initialHead: 50, initialOldest: 1);
        var harness = await RealtimeLogHarness.CreateAsync(database);
        await using var _ = harness;
        var dispatcher = new RealtimeDispatcher(
            harness.Log,
            [source.Instance],
            Options.Create(new RealtimeOptions()),
            NullLogger<RealtimeDispatcher>.Instance);
        await dispatcher.InitializeAsync(CancellationToken.None);

        var behindChannel = Channel.CreateUnbounded<RealtimeDelivery>();
        await using var behindSub = await SubscribeLiveAsync(dispatcher, behindChannel.Writer, 50);

        source.Advance(head: 70, oldest: 1);
        var recentChannel = Channel.CreateUnbounded<RealtimeDelivery>();
        await using var recentSub = await SubscribeLiveAsync(dispatcher, recentChannel.Writer, 70);

        source.Advance(head: 100, oldest: 60, MakeEvent(81));
        await dispatcher.DispatchOnceAsync(CancellationToken.None);

        var behindReset = (await ReadNextAsync(behindChannel.Reader)).Should().BeOfType<RealtimeDelivery.Reset>().Subject;
        behindReset.Reason.Should().Be(RealtimeResetReasons.Retention);
        behindReset.Head.Should().Be(100);

        var recentEvent = (await ReadNextAsync(recentChannel.Reader)).Should().BeOfType<RealtimeDelivery.Event>().Subject;
        recentEvent.Value.Sequence.Should().Be(81);
    }

    private async Task<(
        RealtimeLogHarness Harness,
        RealtimeDispatcher Dispatcher,
        Channel<RealtimeDelivery> Channel,
        RealtimeSubscription Subscription)> CreateLiveSubscriberAsync(IRealtimeFamilySource source)
    {
        var harness = await RealtimeLogHarness.CreateAsync(database);
        var dispatcher = new RealtimeDispatcher(
            harness.Log,
            [source],
            Options.Create(new RealtimeOptions()),
            NullLogger<RealtimeDispatcher>.Instance);
        await dispatcher.InitializeAsync(CancellationToken.None);
        var channel = Channel.CreateUnbounded<RealtimeDelivery>();
        var subscription = await SubscribeLiveAsync(dispatcher, channel.Writer, null);
        return (harness, dispatcher, channel, subscription);
    }

    private static async Task<RealtimeSubscription> SubscribeLiveAsync(
        RealtimeDispatcher dispatcher,
        ChannelWriter<RealtimeDelivery> writer,
        long? after)
    {
        var subscription = (RealtimeSubscription)dispatcher.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.Features, [], after, writer));
        using var timeout = new CancellationTokenSource(DeliveryTimeout);
        while (!subscription.IsLive)
        {
            await Task.Delay(10, timeout.Token);
        }

        return subscription;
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

    private sealed class FakeFeatureSource
    {
        private readonly Lock _gate = new();
        private long _head;
        private long _oldest;
        private RealtimeEvent[] _events = [];

        public FakeFeatureSource(long initialHead, long initialOldest)
        {
            _head = initialHead;
            _oldest = initialOldest;
            Instance = Substitute.For<IRealtimeFamilySource>();
            Instance.Family.Returns(RealtimeFamily.Features);
            Instance.ReadHeadAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(ReadHead()));
            Instance.ReadWindowAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(ReadWindow()));
            Instance.ReadAfterAsync(
                    Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult<IReadOnlyList<RealtimeEvent>>(ReadAfter(call.ArgAt<long>(0), call.ArgAt<int>(2))));
        }

        public IRealtimeFamilySource Instance { get; }

        public void Advance(long head, long oldest, params RealtimeEvent[] events)
        {
            lock (_gate)
            {
                _head = head;
                _oldest = oldest;
                _events = events;
            }
        }

        private long ReadHead()
        {
            lock (_gate)
            {
                return _head;
            }
        }

        private RealtimeLogWindow ReadWindow()
        {
            lock (_gate)
            {
                return new RealtimeLogWindow(RealtimeFamily.Features, _oldest, _head);
            }
        }

        private RealtimeEvent[] ReadAfter(long after, int limit)
        {
            lock (_gate)
            {
                return _events
                    .Where(item => item.Sequence > after)
                    .Take(limit)
                    .ToArray();
            }
        }
    }
}
