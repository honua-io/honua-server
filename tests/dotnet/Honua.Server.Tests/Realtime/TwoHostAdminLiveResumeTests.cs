// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Realtime;

// Cross-host resume acceptance tests for admin live SSE across graceful and mid-stream task
// replacement on one shared PostgreSQL database.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Streaming)]
public sealed class TwoHostAdminLiveResumeTests
{
    private const int TotalEvents = 16;
    private const int BeforeStopCount = 6;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    [IntegrationTheory]
    [InlineData(TaskStopMode.Graceful)]
    [InlineData(TaskStopMode.MidStream)]
    [Endpoint("GET /api/v1/admin/live")]
    public async Task AdminLive_AfterTaskBStops_LastEventIdOnTaskA_ReplaysRemainingWithoutLoss(
        TaskStopMode stopMode)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.Standard), cts.Token);
        var marker = $"adm-{Guid.NewGuid():N}";
        var committed = new List<string>();
        var before = await ReadInitialAdminEventsAsync(
            new AdminRun { Pair = pair, Marker = marker, Mode = stopMode, Committed = committed }, cts.Token);
        before.Should().NotBeEmpty();

        var after = await ResumeAdminAsync(
            pair.TaskA, new(marker, before[^1].Id, TotalEvents - before.Count), cts.Token);
        AssertAdminOrder(before, after, committed);
    }

    private sealed record AdminRun
    {
        public required TwoHostPair Pair { get; init; }
        public required string Marker { get; init; }
        public required TaskStopMode Mode { get; init; }
        public required List<string> Committed { get; init; }
    }

    private sealed record AdminResumeSpec(string Marker, string LastEventId, int Remaining);

    private sealed record AdminReadSpec(string Marker, int Count);

    private sealed record AdminClosedReadSpec(string Marker, TaskCompletionSource FirstSeen);

    private sealed record AdminFrame(string Id, string Marker);

    private static async Task<IReadOnlyList<AdminFrame>> ReadInitialAdminEventsAsync(
        AdminRun run, CancellationToken ct)
    {
        using var subscriber = run.Pair.TaskB.CreateAdminClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            subscriber, new SseRequestSpec { Path = "/api/v1/admin/live?topics=proposals" }, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);

        return run.Mode == TaskStopMode.Graceful
            ? await RunGracefulAdminAsync(run, reader, ct)
            : await RunMidStreamAdminAsync(run, reader, ct);
    }

    private static async Task<IReadOnlyList<AdminFrame>> RunGracefulAdminAsync(
        AdminRun run, StreamReader reader, CancellationToken ct)
    {
        var reading = ReadAdminFramesAsync(reader, new(run.Marker, BeforeStopCount), ct);
        for (var i = 0; i < BeforeStopCount; i++)
        {
            run.Committed.Add(await PublishAdminEventAsync(run.Pair.TaskA, $"{run.Marker}-{i}", ct));
        }

        var before = await reading;
        await run.Pair.StopTaskBAsync();
        for (var i = BeforeStopCount; i < TotalEvents; i++)
        {
            run.Committed.Add(await PublishAdminEventAsync(run.Pair.TaskA, $"{run.Marker}-{i}", ct));
        }

        return before;
    }

    private static async Task<IReadOnlyList<AdminFrame>> RunMidStreamAdminAsync(
        AdminRun run, StreamReader reader, CancellationToken ct)
    {
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = ReadAdminUntilClosedAsync(reader, new(run.Marker, firstSeen), ct);
        for (var i = 0; i < TotalEvents; i++)
        {
            if (i == BeforeStopCount)
            {
                await Task.WhenAny(firstSeen.Task, reading).WaitAsync(ct);
                await run.Pair.StopTaskBAsync();
            }

            run.Committed.Add(await PublishAdminEventAsync(run.Pair.TaskA, $"{run.Marker}-{i}", ct));
        }

        return await reading;
    }

    private static async Task<IReadOnlyList<AdminFrame>> ResumeAdminAsync(
        WebAppFixture taskA, AdminResumeSpec spec, CancellationToken ct)
    {
        using var client = taskA.CreateAdminClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            client,
            new SseRequestSpec { Path = "/api/v1/admin/live?topics=proposals", LastEventId = spec.LastEventId },
            ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);
        return await ReadAdminFramesAsync(reader, new(spec.Marker, spec.Remaining), ct);
    }

    private static async Task<string> PublishAdminEventAsync(
        WebAppFixture taskA, string tag, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToElement(new { marker = tag });
        var publisher = taskA.GetService<AdminRealtimePublisher>();
        await publisher.PublishAsync(new AdminRealtimeMessage("proposals", "proposal.updated", payload), ct);
        return tag;
    }

    private static async Task<IReadOnlyList<AdminFrame>> ReadAdminFramesAsync(
        StreamReader reader, AdminReadSpec spec, CancellationToken ct)
    {
        var frames = new List<AdminFrame>(spec.Count);
        while (frames.Count < spec.Count)
        {
            var frame = await SseEventReader.ReadNextAsync(reader, ct);
            frame.Should().NotBeNull("admin live SSE stream closed early");
            if (TryParseAdminFrame(frame!, spec.Marker) is { } parsed)
            {
                frames.Add(parsed);
            }
        }

        return frames;
    }

    private static async Task<IReadOnlyList<AdminFrame>> ReadAdminUntilClosedAsync(
        StreamReader reader, AdminClosedReadSpec spec, CancellationToken ct)
    {
        var frames = new List<AdminFrame>();
        try
        {
            while (await SseEventReader.ReadNextAsync(reader, ct) is { } frame)
            {
                if (TryParseAdminFrame(frame, spec.Marker) is { } parsed)
                {
                    frames.Add(parsed);
                    spec.FirstSeen.TrySetResult();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // Task stop aborts the in-flight HTTP response.
        }

        return frames;
    }

    private static AdminFrame? TryParseAdminFrame(SseEventFrame frame, string marker)
    {
        if (frame.EventName != "proposal.updated")
        {
            return null;
        }

        using var doc = JsonDocument.Parse(frame.Data);
        if (!doc.RootElement.TryGetProperty("marker", out var prop) ||
            prop.GetString() is not { } tag ||
            !tag.StartsWith(marker, StringComparison.Ordinal))
        {
            return null;
        }

        frame.Id.Should().StartWith("admin:");
        return new AdminFrame(frame.Id!, tag);
    }

    private static void AssertAdminOrder(
        IReadOnlyList<AdminFrame> before, IReadOnlyList<AdminFrame> after, List<string> committed)
    {
        var union = before.Concat(after)
            .GroupBy(frame => frame.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        union.Select(frame => frame.Marker).Should().Equal(committed);
    }
}
