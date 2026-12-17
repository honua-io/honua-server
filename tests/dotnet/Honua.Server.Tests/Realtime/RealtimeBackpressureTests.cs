// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Honua.Core.Features.Realtime;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Realtime;

// Backpressure acceptance tests: a slow consumer's queue stays strictly bounded, closes with
// slow-consumer when full, and resumes from its last sequence without losing any committed event.
[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.Streaming)]
public sealed class RealtimeBackpressureTests
{
    private const int ChannelCapacity = 16;
    private const int InitialEvents = 5;
    private const int OverflowEvents = 80;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    [IntegrationTest(Timeout = 240000)]
    [Operation(Operations.TestInfrastructure)]
    public async Task SlowConsumer_IsClosedAndResumesWithoutLoss()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.Standard), cts.Token);
        var scope = $"bp-{Guid.NewGuid():N}";
        var slowClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var meter = WatchSlowConsumerMetric(() => slowClosed.TrySetResult());

        var providerA = pair.TaskA.GetService<IRealtimeFanoutProvider>();
        var providerB = pair.TaskB.GetService<IRealtimeFanoutProvider>();
        var slowChannel = Channel.CreateBounded<RealtimeDelivery>(ChannelCapacity);
        var committed = new List<long>();
        long lastReadSeq;
        await using (var slowSub = (RealtimeSubscription)providerB.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.Admin, [scope], After: null, slowChannel.Writer)))
        {
            await WaitUntilLiveAsync(slowSub, cts.Token);
            lastReadSeq = await DeliverInitialBatchAsync(
                new ProviderBatch { Publisher = providerA, Reader = slowChannel.Reader, Scope = scope, Committed = committed },
                cts.Token);
            await OverflowSlowConsumerAsync(
                new ProviderOverflow { Publisher = providerA, Channel = slowChannel, Scope = scope, Committed = committed },
                slowClosed.Task,
                cts.Token);
        }

        slowClosed.Task.IsCompletedSuccessfully.Should().BeTrue();
        var resumed = await ResumeAllAfterAsync(providerB, new(scope, lastReadSeq, OverflowEvents), cts.Token);
        resumed.Select(item => item.Sequence).Should().Equal(committed.Skip(InitialEvents));
    }

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task SlowFeatureConsumer_IsClosedAndHttpSseResumeRecoversWithoutLoss()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        var overrides = new Dictionary<string, string?>
        {
            ["FeatureStreaming:MaxBufferPerConnection"] = ChannelCapacity.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.Standard, overrides), cts.Token);
        TwoHostFeatureHarness.EnableEditing(pair.TaskA);
        TwoHostFeatureHarness.EnableEditing(pair.TaskB);
        await TwoHostRealtimeSupport.WarmFeatureRelaysAsync(pair, cts.Token);

        var marker = $"bpfeat-{Guid.NewGuid():N}";
        var sessionsB = pair.TaskB.GetService<FeatureStreamSessionManager>();
        var dropsBefore = sessionsB.SlowConsumerDrops;
        var committed = new List<long>();
        long lastCursor;
        using (var slow = sessionsB.CreateSession("SSE", "slow-consumer-test"))
        {
            sessionsB.MarkDrainStarted(slow.SessionId, minimumGrace: 0);
            sessionsB.ClearDrainGrace(slow.SessionId);
            lastCursor = await ReadInitialFeatureEditsAsync(
                new FeatureBatch { TaskA = pair.TaskA, SlowSession = slow, Marker = marker, Committed = committed },
                cts.Token);
            await OverflowFeatureSessionAsync(
                new FeatureBatch { TaskA = pair.TaskA, SlowSession = slow, Marker = marker, Committed = committed },
                cts.Token);
        }

        sessionsB.SlowConsumerDrops.Should().BeGreaterThan(dropsBefore);
        await AssertHttpSseResumesAllMissedEditsAsync(
            pair.TaskB, new(marker, lastCursor, committed.Skip(InitialEvents).ToArray()), cts.Token);
    }

    private sealed record ProviderBatch
    {
        public required IRealtimeFanoutProvider Publisher { get; init; }
        public required ChannelReader<RealtimeDelivery> Reader { get; init; }
        public required string Scope { get; init; }
        public required List<long> Committed { get; init; }
    }

    private sealed record ProviderOverflow
    {
        public required IRealtimeFanoutProvider Publisher { get; init; }
        public required Channel<RealtimeDelivery> Channel { get; init; }
        public required string Scope { get; init; }
        public required List<long> Committed { get; init; }
    }

    private sealed record ResumeSpec(string Scope, long AfterSequence, int ExpectedCount);

    private sealed record FeatureBatch
    {
        public required WebAppFixture TaskA { get; init; }
        public required FeatureStreamSession SlowSession { get; init; }
        public required string Marker { get; init; }
        public required List<long> Committed { get; init; }
    }

    private sealed record HttpResumeCheck(string Marker, long LastCursor, long[] ExpectedObjectIds);

    private sealed record AdminAppend(string Scope, int Ordinal);

    private static MeterListener WatchSlowConsumerMetric(Action onClose)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, active) =>
        {
            if (instrument.Name == "honua.realtime.slow_consumer.closed")
            {
                active.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
        {
            if (value > 0)
            {
                onClose();
            }
        });
        listener.Start();
        return listener;
    }

    private static async Task WaitUntilLiveAsync(RealtimeSubscription subscription, CancellationToken ct)
    {
        while (!subscription.IsLive)
        {
            await Task.Delay(15, ct);
        }
    }

    private static async Task<long> DeliverInitialBatchAsync(ProviderBatch batch, CancellationToken ct)
    {
        long lastSeq = 0;
        for (var i = 0; i < InitialEvents; i++)
        {
            var pos = await AppendAdminEventAsync(batch.Publisher, new(batch.Scope, i), ct);
            batch.Committed.Add(pos.Sequence);
        }

        for (var i = 0; i < InitialEvents; i++)
        {
            var delivery = await batch.Reader.ReadAsync(ct);
            var item = delivery.Should().BeOfType<RealtimeDelivery.Event>().Subject;
            lastSeq = item.Value.Sequence;
        }

        return lastSeq;
    }

    private static async Task OverflowSlowConsumerAsync(
        ProviderOverflow overflow, Task slowClosedMetric, CancellationToken ct)
    {
        for (var i = 0; i < OverflowEvents; i++)
        {
            var pos = await AppendAdminEventAsync(overflow.Publisher, new(overflow.Scope, InitialEvents + i), ct);
            overflow.Committed.Add(pos.Sequence);
            overflow.Channel.Reader.Count.Should().BeLessThanOrEqualTo(
                ChannelCapacity, "buffered frames must stay strictly bounded");
        }

        await slowClosedMetric.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var error = await DrainUntilClosedAsync(overflow.Channel.Reader, ct);
        error.Should().BeOfType<RealtimeSubscriptionClosedException>()
            .Which.Reason.Should().Be(RealtimeResetReasons.SlowConsumer);
    }

    private static async Task<Exception?> DrainUntilClosedAsync(
        ChannelReader<RealtimeDelivery> reader, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var drained = 0;
        try
        {
            await foreach (var _ in reader.ReadAllAsync(deadline.Token))
            {
                drained++;
            }

            return null;
        }
        catch (RealtimeSubscriptionClosedException ex)
        {
            drained.Should().BeLessThanOrEqualTo(ChannelCapacity, "a stalled consumer never buffers past capacity");
            return ex;
        }
    }

    private static async Task<IReadOnlyList<RealtimeEvent>> ResumeAllAfterAsync(
        IRealtimeFanoutProvider provider, ResumeSpec spec, CancellationToken ct)
    {
        var healthy = Channel.CreateBounded<RealtimeDelivery>(256);
        await using var sub = provider.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.Admin, [spec.Scope], After: spec.AfterSequence, healthy.Writer));
        var results = new List<RealtimeEvent>(spec.ExpectedCount);
        while (results.Count < spec.ExpectedCount)
        {
            var delivery = await healthy.Reader.ReadAsync(ct);
            if (delivery is RealtimeDelivery.Event item)
            {
                results.Add(item.Value);
            }
        }

        return results;
    }

    private static ValueTask<RealtimePosition> AppendAdminEventAsync(
        IRealtimeFanoutProvider provider, AdminAppend item, CancellationToken ct)
        => provider.AppendAsync(
            new RealtimeEventDraft(
                RealtimeFamily.Admin,
                item.Scope,
                "backpressure.item",
                JsonSerializer.SerializeToElement(new { ordinal = item.Ordinal })),
            null,
            ct);

    private static async Task<long> ReadInitialFeatureEditsAsync(FeatureBatch batch, CancellationToken ct)
    {
        using var writer = batch.TaskA.CreateAdminClient();
        for (var i = 0; i < InitialEvents; i++)
        {
            batch.Committed.Add(await TwoHostFeatureHarness.AddAsync(writer, $"{batch.Marker}-{i}", ct));
        }

        long lastCursor = 0;
        var seen = 0;
        while (seen < InitialEvents)
        {
            var msg = await batch.SlowSession.Reader.ReadAsync(ct);
            if (!msg.IsHeartbeat && MatchesMarker(msg, batch.Marker))
            {
                lastCursor = msg.Envelope.Cursor;
                seen++;
            }
        }

        return lastCursor;
    }

    private static async Task OverflowFeatureSessionAsync(FeatureBatch batch, CancellationToken ct)
    {
        using var writer = batch.TaskA.CreateAdminClient();
        for (var i = 0; i < 40; i++)
        {
            batch.Committed.Add(await TwoHostFeatureHarness.AddAsync(writer, $"{batch.Marker}-{InitialEvents + i}", ct));
            if (batch.SlowSession.Reader.CanCount)
            {
                batch.SlowSession.Reader.Count.Should().BeLessThanOrEqualTo(ChannelCapacity);
            }
        }

        await WaitUntilCancelledAsync(batch.SlowSession.DisconnectToken, ct);
    }

    private static async Task WaitUntilCancelledAsync(CancellationToken disconnectToken, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = disconnectToken.Register(() => tcs.TrySetResult());
        await tcs.Task.WaitAsync(deadline.Token);
        disconnectToken.IsCancellationRequested.Should().BeTrue("a stalled slow consumer must be disconnected");
    }

    private static async Task AssertHttpSseResumesAllMissedEditsAsync(
        WebAppFixture taskB, HttpResumeCheck check, CancellationToken ct)
    {
        using var client = taskB.CreateAdminClient();
        var cursorId = FeatureStreamCursor.Format(check.LastCursor);
        using var response = await TwoHostFeatureHarness.OpenStreamAsync(client, cursorId, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var stream = new MarkedFeatureStream(check.Marker);
        var frames = new List<FeatureFrame>(check.ExpectedObjectIds.Length);
        await foreach (var frame in stream.ReadAsync(reader, ct))
        {
            frames.Add(frame);
            if (frames.Count == check.ExpectedObjectIds.Length)
            {
                break;
            }
        }

        frames.Select(frame => frame.ObjectId).Should().Equal(check.ExpectedObjectIds);
        frames.Select(frame => frame.Generation).Should().OnlyHaveUniqueItems().And.BeInAscendingOrder();
    }

    private static bool MatchesMarker(FeatureStreamMessage message, string marker)
        => message.Envelope.Attributes is { } attrs &&
           attrs.TryGetValue("name", out var name) &&
           name.ValueKind == JsonValueKind.String &&
           name.GetString()?.StartsWith(marker, StringComparison.Ordinal) == true;
}
