// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Realtime;

// Specification realtime-cross-node-rc3 section 12, tests 1 and 3, for feature streams. Each task
// is what a serving process runs: its listener, its tail, its dispatcher, its relay and its stream
// sessions, over the one shared database. Edits are plain SQL, so no task knows about them except
// through the change log. The latency targets are wall-clock, so the class runs alone rather
// than beside other test classes competing for the same CPU and database.
[Collection("Performance")]
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class TwoTaskFeatureStreamTests(FeatureChangeDatabaseFixture database) : IClassFixture<FeatureChangeDatabaseFixture>
{
    private const int Edits = 200;
    private static readonly TimeSpan _deliveryTimeout = TimeSpan.FromSeconds(30);

    [IntegrationTest(Timeout = 240000)]
    public async Task DirectSqlEdits_ReachASubscriberOnAnotherTask_OnceInOrderWithinTarget()
    {
        var result = await MeasureCrossTaskDeliveryAsync(734210, listen: true);

        Percentile(result.Latencies, 0.95).Should().BeLessThanOrEqualTo(
            TimeSpan.FromMilliseconds(500),
            result.Describe());
    }

    [IntegrationTest(Timeout = 240000)]
    public async Task DirectSqlEdits_WithoutAListener_ReachAnotherTaskWithinTheDegradedPoll()
    {
        var result = await MeasureCrossTaskDeliveryAsync(734211, listen: false);

        Percentile(result.Latencies, 0.95).Should().BeLessThanOrEqualTo(
            TimeSpan.FromMilliseconds(1_500),
            result.Describe());
        result.Latencies.Max().Should().BeLessThanOrEqualTo(
            TimeSpan.FromSeconds(3),
            result.Describe());
    }

    [IntegrationTest(Timeout = 240000)]
    public Task Resume_AfterGracefulTaskStop_OnAnotherTask_LosesNothing()
        => ResumeAfterTaskStopAsync(734212, graceful: true);

    [IntegrationTest(Timeout = 240000)]
    public Task Resume_AfterAbruptTaskStop_OnAnotherTask_LosesNothing()
        => ResumeAfterTaskStopAsync(734213, graceful: false);

    private async Task<DeliveryMeasurement> MeasureCrossTaskDeliveryAsync(int layerId, bool listen)
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, layerId);
        await layer.InsertAsync("""{"warm-up":true}""");
        await using var taskA = await FeatureTask.StartAsync(database, listen);
        await using var taskB = await FeatureTask.StartAsync(database, listen);
        using var subscriber = taskB.Sessions.CreateSession("sse", "two-task");

        // Complete one live delivery after listener startup and relay live handoff so the tail has
        // exited any initial pre-connect degraded poll and Npgsql/JSON paths are warm before measuring.
        var warmupReading = ReadAsync(subscriber, layerId, 1);
        await layer.InsertAsync("""{"warm-up":"live"}""");
        await warmupReading;

        var committed = new Dictionary<long, long>();
        var reading = ReadAsync(subscriber, layerId, Edits);
        for (var i = 0; i < Edits; i++)
        {
            var objectId = await layer.InsertAsync("""{"n":1}""");
            committed[objectId] = Stopwatch.GetTimestamp();
        }

        var received = await reading;
        var generations = (await layer.GenerationsAsync()).Skip(2);
        received.Select(frame => frame.Generation).Should().Equal(generations, "every edit arrives once, in generation order");
        var latencies = received.Select(frame => Stopwatch.GetElapsedTime(committed[frame.ObjectId], frame.ReceivedAt)).ToArray();
        return new DeliveryMeasurement(latencies, taskB.DescribeListener());
    }

    // A subscriber reads part of the stream from task A; A stops while edits continue; the client
    // reconnects to task B with its last id, as an SSE stream does: B's live session first, then a
    // replay after that id, then the live frames the replay did not cover.
    private async Task ResumeAfterTaskStopAsync(int layerId, bool graceful)
    {
        const int beforeStop = 50;
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, layerId);
        await layer.InsertAsync("""{"warm-up":true}""");
        await using var taskA = await FeatureTask.StartAsync(database, listen: true);
        await using var taskB = await FeatureTask.StartAsync(database, listen: true);

        IReadOnlyList<Frame> fromA;
        using (var subscriberOnA = taskA.Sessions.CreateSession("sse", "before-stop"))
        {
            var reading = ReadAsync(subscriberOnA, layerId, beforeStop);
            for (var i = 0; i < beforeStop; i++)
            {
                await layer.InsertAsync("""{"n":1}""");
            }

            fromA = await reading;
        }

        await taskA.StopAsync(graceful);
        using var subscriberOnB = taskB.Sessions.CreateSession("sse", "after-stop");
        var writing = Task.Run(async () =>
        {
            for (var i = beforeStop; i < Edits; i++)
            {
                await layer.InsertAsync("""{"n":1}""");
            }
        });

        var lastId = fromA[^1].Generation;
        var replayed = await ReplayAsync(taskB.Store, layerId, lastId);
        await writing;
        var expected = (await layer.GenerationsAsync()).Skip(1).ToArray();
        var live = await ReadThroughAsync(subscriberOnB, layerId, expected[^1]);

        AssertResumedGenerations(fromA, replayed, live, expected);
    }

    private static void AssertResumedGenerations(
        IReadOnlyList<Frame> fromA, IReadOnlyList<long> replayed, IReadOnlyList<Frame> live, long[] expected)
    {
        var union = fromA.Select(frame => frame.Generation)
            .Concat(replayed)
            .Concat(live.Select(frame => frame.Generation))
            .Distinct()
            .ToArray();
        union.Should().Equal(expected, "the union of what the client received, deduplicated by id, is the committed set in order");
    }

    private static async Task<IReadOnlyList<long>> ReplayAsync(PostgresFeatureChangeEventStore store, int layerId, long after)
    {
        var replayed = new List<long>();
        var cursor = after;
        while (true)
        {
            var page = await store.QueryAsync(new FeatureChangeEventQuery(cursor, null, null, 50));
            replayed.AddRange(page.Where(change => change.LayerId == layerId).Select(change => change.Cursor));
            if (page.Count < 50)
            {
                return replayed;
            }

            cursor = page[^1].Cursor;
        }
    }

    private static async Task<IReadOnlyList<Frame>> ReadAsync(FeatureStreamSession session, int layerId, int count)
    {
        using var timeout = new CancellationTokenSource(_deliveryTimeout);
        var frames = new List<Frame>();
        while (frames.Count < count)
        {
            var message = await session.Reader.ReadAsync(timeout.Token);
            if (!message.IsHeartbeat && message.Envelope.LayerId == layerId)
            {
                frames.Add(new Frame(message.Envelope.Cursor, message.Envelope.ObjectId, Stopwatch.GetTimestamp()));
            }
        }

        return frames;
    }

    private static async Task<IReadOnlyList<Frame>> ReadThroughAsync(FeatureStreamSession session, int layerId, long lastGeneration)
    {
        using var timeout = new CancellationTokenSource(_deliveryTimeout);
        var frames = new List<Frame>();
        while (frames.Count == 0 || frames[^1].Generation < lastGeneration)
        {
            var message = await session.Reader.ReadAsync(timeout.Token);
            if (!message.IsHeartbeat && message.Envelope.LayerId == layerId)
            {
                frames.Add(new Frame(message.Envelope.Cursor, message.Envelope.ObjectId, Stopwatch.GetTimestamp()));
            }
        }

        return frames;
    }

    private static TimeSpan Percentile(IReadOnlyList<TimeSpan> values, double percentile)
    {
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Ceiling(percentile * sorted.Length) - 1];
    }

    private readonly record struct Frame(long Generation, long ObjectId, long ReceivedAt);

    private readonly record struct DeliveryMeasurement(
        IReadOnlyList<TimeSpan> Latencies,
        string ListenerState)
    {
        public string Describe()
            => string.Create(
                CultureInfo.InvariantCulture,
                $"p50={Percentile(Latencies, 0.50).TotalMilliseconds:F1}ms, " +
                $"p95={Percentile(Latencies, 0.95).TotalMilliseconds:F1}ms, " +
                $"max={Latencies.Max().TotalMilliseconds:F1}ms, " +
                $"listener={ListenerState}");
    }

    // One serving task over the shared database.
    private sealed class FeatureTask : IAsyncDisposable
    {
        private readonly RealtimeTailBackgroundService _tail;
        private readonly FeatureStreamRealtimeRelay _relay;
        private bool _stopped;

        private readonly RealtimeListener _listener;

        // The task owns everything it builds, the listener's connection included, and releases
        // it when stopped, however the stop happens.
        private FeatureTask(FeatureChangeDatabaseFixture database, bool listen)
        {
            var options = Options.Create(new RealtimeOptions());
            var jobs = new JobStoreDatabase(database.DataSource);
            var log = new PostgresRealtimeEventLog(jobs);
            var changes = new PostgresFeatureChangeLog(jobs, new RealtimeCapabilityLimits(options), TimeProvider.System);
            var dispatcher = new RealtimeDispatcher(log, [changes], options, NullLogger<RealtimeDispatcher>.Instance);
            var presence = new RealtimePresenceBatcher(log);
            _listener = RealtimeListener.Create(
                listen ? database.ConnectionString : null,
                options,
                NullLogger<RealtimeListener>.Instance);
            _tail = new RealtimeTailBackgroundService(dispatcher, presence, _listener, options, NullLogger<RealtimeTailBackgroundService>.Instance);
            Sessions = new FeatureStreamSessionManager(
                Options.Create(new FeatureStreamOptions()),
                NullLogger<FeatureStreamSessionManager>.Instance,
                TestTelemetry.CreateFeatureStreamMetrics());
            _relay = new FeatureStreamRealtimeRelay(
                new PostgresRealtimeFanoutProvider(log, dispatcher, presence),
                Sessions,
                NullLogger<FeatureStreamRealtimeRelay>.Instance);
            Store = new PostgresFeatureChangeEventStore(changes);
        }

        public FeatureStreamSessionManager Sessions { get; }

        public PostgresFeatureChangeEventStore Store { get; }

        public string DescribeListener()
            => string.Create(
                CultureInfo.InvariantCulture,
                $"{(_listener.IsConnected ? "connected" : "disconnected")} (reconnects={_listener.Reconnects})");

        public static async Task<FeatureTask> StartAsync(FeatureChangeDatabaseFixture database, bool listen)
        {
            var task = new FeatureTask(database, listen);
            try
            {
                await task._tail.StartAsync(CancellationToken.None);
                await task._relay.StartAsync(CancellationToken.None);
                await WaitUntilLiveAsync(task._relay);
                if (listen)
                {
                    await WaitUntilListenerConnectedAsync(task._listener);
                }
                return task;
            }
            catch
            {
                await task.DisposeAsync();
                throw;
            }
        }

        // Graceful stops the services; abrupt abandons them, as a killed process does.
        public async Task StopAsync(bool graceful)
        {
            _stopped = true;
            if (graceful)
            {
                await _relay.StopAsync(CancellationToken.None);
                await _tail.StopAsync(CancellationToken.None);
            }

            _relay.Dispose();
            _tail.Dispose();
            Sessions.Dispose();
            await _listener.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (!_stopped)
            {
                await StopAsync(graceful: true);
            }
        }

        // Edits made after this are after the relay's starting head and reach live delivery directly,
        // so the post-start warm-up edit exercises the live NOTIFY/dispatch path rather than replay.
        private static async Task WaitUntilLiveAsync(FeatureStreamRealtimeRelay relay)
        {
            using var timeout = new CancellationTokenSource(_deliveryTimeout);
            while (relay.Position == 0 || !relay.IsLive)
            {
                await Task.Delay(20, timeout.Token);
            }
        }

        // The listener opens a dedicated connection and issues LISTEN for every family
        // asynchronously; waiting until it is connected keeps measurements on the NOTIFY path.
        private static async Task WaitUntilListenerConnectedAsync(RealtimeListener listener)
        {
            using var timeout = new CancellationTokenSource(_deliveryTimeout);
            while (!listener.IsConnected)
            {
                await Task.Delay(20, timeout.Token);
            }
        }
    }
}
