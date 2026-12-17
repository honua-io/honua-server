// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Honua.Core.Features.Realtime;
using Honua.Server.Features.Realtime;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Realtime;

// Cross-host resume acceptance tests for observations SSE and collaboration operations
// across graceful and mid-stream task replacement on one shared PostgreSQL database.
[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.Streaming)]
public sealed class TwoHostRealtimeResumeTests
{
    private const int TotalEvents = 16;
    private const int BeforeStopCount = 6;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    [IntegrationTheory]
    [InlineData(TaskStopMode.Graceful)]
    [InlineData(TaskStopMode.MidStream)]
    [Endpoint("GET /sta/v1.1/ObservationsStream")]
    [Endpoint("POST /sta/v1.1/Datastreams({id})/Observations")]
    public async Task Observations_AfterTaskBStops_LastEventIdOnTaskA_ReplaysRemainingWithoutLoss(
        TaskStopMode stopMode)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SensorThings), cts.Token);
        using var writer = pair.TaskA.CreateAdminClient();
        var committed = new List<long>();
        var before = await ReadInitialObservationsAsync(
            new ObservationRun { Pair = pair, Writer = writer, Mode = stopMode, Committed = committed }, cts.Token);
        before.Should().NotBeEmpty();

        var after = await ResumeObservationsAsync(
            pair.TaskA, new(before[^1].Id, TotalEvents - before.Count), cts.Token);
        AssertDeduplicatedOrder(before, after, committed);
    }

    [IntegrationTheory]
    [InlineData(TaskStopMode.Graceful)]
    [InlineData(TaskStopMode.MidStream)]
    [Operation(Operations.TestInfrastructure)]
    public async Task CollabOps_AfterTaskBStops_ResumeFromCursorOnTaskA_ReplaysRemainingWithoutLoss(
        TaskStopMode stopMode)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.Standard), cts.Token);
        var scope = $"map-{Guid.NewGuid():N}";
        var committed = new List<long>();
        var before = await ReadInitialCollabOpsAsync(
            new CollabRun { Pair = pair, Scope = scope, Mode = stopMode, Committed = committed }, cts.Token);
        before.Should().NotBeEmpty();

        var resumed = await ResumeCollabOpsAsync(
            pair.TaskA, new(scope, before[^1].Sequence, TotalEvents - before.Count), cts.Token);
        var union = before.Concat(resumed)
            .GroupBy(item => item.Sequence)
            .Select(group => group.First())
            .ToArray();
        union.Select(item => item.Sequence).Should().Equal(committed);
    }

    private sealed record ObservationRun
    {
        public required TwoHostPair Pair { get; init; }
        public required HttpClient Writer { get; init; }
        public required TaskStopMode Mode { get; init; }
        public required List<long> Committed { get; init; }
    }

    private sealed record ObservationResumeSpec(string LastEventId, int Remaining);

    private sealed record CollabRun
    {
        public required TwoHostPair Pair { get; init; }
        public required string Scope { get; init; }
        public required TaskStopMode Mode { get; init; }
        public required List<long> Committed { get; init; }
    }

    private sealed record CollabResumeSpec(string Scope, long ResumeFrom, int Remaining);

    private sealed record CollabBatchTarget(List<RealtimeEvent> Buffer, int Required);

    private sealed record ObservationFrame(string Id, long ObservationId);

    private static async Task<IReadOnlyList<ObservationFrame>> ReadInitialObservationsAsync(
        ObservationRun run, CancellationToken ct)
    {
        using var subscriber = run.Pair.TaskB.CreateAdminClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            subscriber, new SseRequestSpec { Path = "/sta/v1.1/ObservationsStream?datastreamId=1" }, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);

        return run.Mode == TaskStopMode.Graceful
            ? await RunGracefulObservationsAsync(run, reader, ct)
            : await RunMidStreamObservationsAsync(run, reader, ct);
    }

    private static async Task<IReadOnlyList<ObservationFrame>> RunGracefulObservationsAsync(
        ObservationRun run, StreamReader reader, CancellationToken ct)
    {
        var reading = ReadObservationFramesAsync(reader, BeforeStopCount, ct);
        for (var i = 0; i < BeforeStopCount; i++)
        {
            run.Committed.Add(await PostObservationAsync(run.Writer, i + 100, ct));
        }

        var before = await reading;
        await run.Pair.StopTaskBAsync();
        for (var i = BeforeStopCount; i < TotalEvents; i++)
        {
            run.Committed.Add(await PostObservationAsync(run.Writer, i + 100, ct));
        }

        return before;
    }

    private static async Task<IReadOnlyList<ObservationFrame>> RunMidStreamObservationsAsync(
        ObservationRun run, StreamReader reader, CancellationToken ct)
    {
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = ReadObservationsUntilClosedAsync(reader, firstSeen, ct);
        for (var i = 0; i < TotalEvents; i++)
        {
            if (i == BeforeStopCount)
            {
                await Task.WhenAny(firstSeen.Task, reading).WaitAsync(ct);
                await run.Pair.StopTaskBAsync();
            }

            run.Committed.Add(await PostObservationAsync(run.Writer, i + 200, ct));
        }

        return await reading;
    }

    private static async Task<IReadOnlyList<ObservationFrame>> ResumeObservationsAsync(
        WebAppFixture taskA, ObservationResumeSpec spec, CancellationToken ct)
    {
        using var client = taskA.CreateAdminClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            client,
            new SseRequestSpec { Path = "/sta/v1.1/ObservationsStream?datastreamId=1", LastEventId = spec.LastEventId },
            ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);
        return await ReadObservationFramesAsync(reader, spec.Remaining, ct);
    }

    private static async Task<long> PostObservationAsync(HttpClient client, int value, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(
            "/sta/v1.1/Datastreams(1)/Observations", new { result = value }, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("@iot.id").GetInt64();
    }

    private static async Task<IReadOnlyList<ObservationFrame>> ReadObservationFramesAsync(
        StreamReader reader, int count, CancellationToken ct)
    {
        var frames = new List<ObservationFrame>(count);
        while (frames.Count < count)
        {
            var frame = await SseEventReader.ReadNextAsync(reader, ct);
            frame.Should().NotBeNull("observation SSE stream ended before delivering expected frames");
            if (frame!.EventName == "observations")
            {
                frames.Add(ParseObservationFrame(frame));
            }
        }

        return frames;
    }

    private static async Task<IReadOnlyList<ObservationFrame>> ReadObservationsUntilClosedAsync(
        StreamReader reader, TaskCompletionSource firstSeen, CancellationToken ct)
    {
        var frames = new List<ObservationFrame>();
        try
        {
            while (await SseEventReader.ReadNextAsync(reader, ct) is { } frame)
            {
                if (frame.EventName != "observations")
                {
                    continue;
                }

                frames.Add(ParseObservationFrame(frame));
                firstSeen.TrySetResult();
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // Task stop aborts the in-flight HTTP response.
        }

        return frames;
    }

    private static ObservationFrame ParseObservationFrame(SseEventFrame frame)
    {
        frame.Id.Should().StartWith("observations:");
        using var doc = JsonDocument.Parse(frame.Data);
        var id = doc.RootElement.GetProperty("observations")[0].GetProperty("id").GetInt64();
        return new ObservationFrame(frame.Id!, id);
    }

    private static void AssertDeduplicatedOrder(
        IReadOnlyList<ObservationFrame> before, IReadOnlyList<ObservationFrame> after, List<long> committed)
    {
        var union = before.Concat(after)
            .GroupBy(frame => frame.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        union.Select(frame => frame.ObservationId).Should().Equal(committed);
    }

    private static async Task<IReadOnlyList<RealtimeEvent>> ReadInitialCollabOpsAsync(
        CollabRun run, CancellationToken ct)
    {
        var providerA = run.Pair.TaskA.GetService<IRealtimeFanoutProvider>();
        var providerB = run.Pair.TaskB.GetService<IRealtimeFanoutProvider>();
        var channel = Channel.CreateBounded<RealtimeDelivery>(64);
        await using var sub = (RealtimeSubscription)providerB.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.CollabOps, [run.Scope], After: null, channel.Writer));
        while (!sub.IsLive)
        {
            await Task.Delay(15, ct);
        }

        var received = new List<RealtimeEvent>();
        var targetCount = run.Mode == TaskStopMode.Graceful ? BeforeStopCount : 1;
        for (var i = 0; i < TotalEvents; i++)
        {
            if (i == BeforeStopCount)
            {
                await ReadCollabEventsAsync(channel.Reader, new(received, targetCount), ct);
                await run.Pair.StopTaskBAsync();
            }

            var pos = await providerA.AppendAsync(
                new RealtimeEventDraft(RealtimeFamily.CollabOps, run.Scope, "operation-appended",
                    JsonSerializer.SerializeToElement(new { ordinal = i })),
                null,
                ct);
            run.Committed.Add(pos.Sequence);
        }

        return received;
    }

    private static async Task ReadCollabEventsAsync(
        ChannelReader<RealtimeDelivery> reader, CollabBatchTarget target, CancellationToken ct)
    {
        while (target.Buffer.Count < target.Required)
        {
            var delivery = await reader.ReadAsync(ct);
            if (delivery is RealtimeDelivery.Event item)
            {
                target.Buffer.Add(item.Value);
            }
        }
    }

    private static async Task<IReadOnlyList<RealtimeEvent>> ResumeCollabOpsAsync(
        WebAppFixture taskA, CollabResumeSpec spec, CancellationToken ct)
    {
        var providerA = taskA.GetService<IRealtimeFanoutProvider>();
        var channel = Channel.CreateBounded<RealtimeDelivery>(64);
        await using var sub = providerA.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.CollabOps, [spec.Scope], After: spec.ResumeFrom, channel.Writer));
        var results = new List<RealtimeEvent>(spec.Remaining);
        await ReadCollabEventsAsync(channel.Reader, new(results, spec.Remaining), ct);
        return results;
    }
}
