// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Collaboration;
using Honua.Server.Features.Realtime;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Realtime;

// Cross-task collaboration acceptance tests: concurrent edit conflict across two hosts with
// shared PostgreSQL feature locks plus cross-task presence propagation within 750 ms.
[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.Streaming)]
public sealed class TwoTaskCollaborationTests
{
    private const string ServiceId = "test";
    private const int LayerId = 0;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan PresenceTarget = TimeSpan.FromMilliseconds(750);

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task ConcurrentEdits_OnTwoTasks_OneConflictsAndBothSeeTheWinner()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SharedFeatureLocks), cts.Token);
        EnableEditing(pair);
        var objectId = await SeedAndWarmAsync(pair, cts.Token);

        using var subscriberA = pair.TaskA.CreateAdminClient();
        using var subscriberB = pair.TaskB.CreateAdminClient();
        using var responseA = await TwoHostFeatureHarness.OpenStreamAsync(subscriberA, null, cts.Token);
        using var responseB = await TwoHostFeatureHarness.OpenStreamAsync(subscriberB, null, cts.Token);
        using var readerA = new StreamReader(await responseA.Content.ReadAsStreamAsync(cts.Token));
        using var readerB = new StreamReader(await responseB.Content.ReadAsStreamAsync(cts.Token));

        var winner = await RaceLockAndVerifyConflictAsync(pair, objectId, cts.Token);
        await AssertBothStreamsReceiveWinnerAsync(new(readerA, readerB, winner), cts.Token);
        (await pair.TaskA.ReadStoredFeatureNameAsync(LayerId, objectId)).Should().Be(winner.WinnerTag);
    }

    [IntegrationTest(Timeout = 240000)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Presence_EnqueuedOnTaskA_ReachesSubscriberOnTaskB_WithinTarget()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.Standard), cts.Token);
        var scope = $"collab-map-{Guid.NewGuid():N}";
        var providerA = pair.TaskA.GetService<IRealtimeFanoutProvider>();
        var providerB = pair.TaskB.GetService<IRealtimeFanoutProvider>();
        var channel = Channel.CreateBounded<RealtimeDelivery>(64);
        await using var sub = (RealtimeSubscription)providerB.Subscribe(
            new RealtimeSubscriptionRequest(RealtimeFamily.CollabPresence, [scope], After: null, channel.Writer));
        await WaitUntilLiveAsync(sub, cts.Token);
        await WarmPresencePathAsync(new(providerA, channel.Reader, scope), cts.Token);

        var stopwatch = Stopwatch.StartNew();
        EnqueueCoalescedCursor(providerA, scope);
        var delivered = await ReadUntilFinalCursorAsync(channel.Reader, scope, cts.Token);
        stopwatch.Stop();

        stopwatch.Elapsed.Should().BeLessThanOrEqualTo(
            PresenceTarget,
            $"presence took {stopwatch.ElapsedMilliseconds} ms across tasks (target <= {PresenceTarget.TotalMilliseconds} ms)");
        delivered.ScopeKey.Should().Be(scope);
        delivered.Kind.Should().Be("cursor-moved");
        delivered.Payload.GetProperty("x").GetInt32().Should().Be(3);
    }

    private sealed record ConflictOutcome(string WinnerTag, string LoserTag);

    private sealed record DualStreamCheck(StreamReader ReaderA, StreamReader ReaderB, ConflictOutcome Outcome);

    private sealed record EditAttempt
    {
        public required WebAppFixture Host { get; init; }
        public required long ObjectId { get; init; }
        public required string Holder { get; init; }
        public required string Tag { get; init; }
    }

    private sealed record ClaimSpec(WebAppFixture Host, FeatureRef Feature, string Holder);

    private sealed record PresenceWarmup(
        IRealtimeFanoutProvider ProviderA, ChannelReader<RealtimeDelivery> ReaderB, string Scope);

    private static void EnableEditing(TwoHostPair pair)
    {
        TwoHostFeatureHarness.EnableEditing(pair.TaskA);
        TwoHostFeatureHarness.EnableEditing(pair.TaskB);
    }

    private static async Task<long> SeedAndWarmAsync(TwoHostPair pair, CancellationToken ct)
    {
        using var admin = pair.TaskA.CreateAdminClient();
        var objectId = await TwoHostFeatureHarness.AddAsync(admin, $"collab-init-{Guid.NewGuid():N}", ct);
        await TwoHostFeatureHarness.WaitForRelayAsync(pair.TaskA, ct);
        await TwoHostFeatureHarness.WaitForRelayAsync(pair.TaskB, ct);
        return objectId;
    }

    private static async Task<ConflictOutcome> RaceLockAndVerifyConflictAsync(
        TwoHostPair pair, long objectId, CancellationToken ct)
    {
        var feature = FeatureRef.Canonical(ServiceId, LayerId, objectId);
        var claimA = ClaimOnHostAsync(new(pair.TaskA, feature, "editor-a"), ct);
        var claimB = ClaimOnHostAsync(new(pair.TaskB, feature, "editor-b"), ct);
        var results = await Task.WhenAll(claimA, claimB);

        var wins = results.Count(result => result.IsSuccess);
        wins.Should().Be(1, "exactly one concurrent editor wins the shared PostgreSQL lock");
        results.Should().Contain(result => result.Status == FeatureLockClaimStatus.HeldByOther);

        var taskAWon = results[0].IsSuccess;
        var winnerHost = taskAWon ? pair.TaskA : pair.TaskB;
        var loserHost = taskAWon ? pair.TaskB : pair.TaskA;
        var winnerHolder = taskAWon ? "editor-a" : "editor-b";
        var loserHolder = taskAWon ? "editor-b" : "editor-a";
        var winnerTag = $"winner-{Guid.NewGuid():N}";
        var loserTag = $"loser-{Guid.NewGuid():N}";

        await AssertEditRejectedAsLockedAsync(
            new EditAttempt { Host = loserHost, ObjectId = objectId, Holder = loserHolder, Tag = loserTag }, ct);
        await AssertEditAcceptedAsync(
            new EditAttempt { Host = winnerHost, ObjectId = objectId, Holder = winnerHolder, Tag = winnerTag }, ct);
        return new ConflictOutcome(winnerTag, loserTag);
    }

    private static Task<FeatureLockClaimResponse> ClaimOnHostAsync(ClaimSpec spec, CancellationToken ct)
        => spec.Host.GetService<IFeatureLockService>()
            .ClaimAsync(spec.Feature, new LockHolder(spec.Holder), TimeSpan.FromMinutes(2), FeatureLockAccessContext.AuthorizedWrite, ct)
            .AsTask();

    private static async Task AssertEditRejectedAsLockedAsync(EditAttempt attempt, CancellationToken ct)
    {
        using var doc = await PostUpdateAsync(attempt, ct);
        var result = doc.RootElement.GetProperty("updateResults")[0];
        result.GetProperty("success").GetBoolean().Should().BeFalse();
        result.GetProperty("error").GetProperty("code").GetInt32().Should().Be(1005);
    }

    private static async Task AssertEditAcceptedAsync(EditAttempt attempt, CancellationToken ct)
    {
        using var doc = await PostUpdateAsync(attempt, ct);
        doc.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue();
    }

    private static async Task<JsonDocument> PostUpdateAsync(EditAttempt attempt, CancellationToken ct)
    {
        using var client = attempt.Host.CreateAdminClient();
        var json = string.Create(
            CultureInfo.InvariantCulture,
            $$$"""{"updates":[{"attributes":{"objectid":{{{attempt.ObjectId}}},"name":"{{{attempt.Tag}}}"}}]}""");
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Add(FeatureEditLockEnforcement.HolderHeaderName, attempt.Holder);
        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }

    private static async Task AssertBothStreamsReceiveWinnerAsync(DualStreamCheck check, CancellationToken ct)
    {
        var seenA = WaitForWinnerFrameAsync(check.ReaderA, check.Outcome, ct);
        var seenB = WaitForWinnerFrameAsync(check.ReaderB, check.Outcome, ct);
        var frames = await Task.WhenAll(seenA, seenB);
        frames[0].Data.Should().Contain(check.Outcome.WinnerTag);
        frames[1].Data.Should().Contain(check.Outcome.WinnerTag);
    }

    private static async Task<SseEventFrame> WaitForWinnerFrameAsync(
        StreamReader reader, ConflictOutcome outcome, CancellationToken ct)
    {
        while (await SseEventReader.ReadNextAsync(reader, ct) is { } frame)
        {
            if (frame.EventName != "feature-change")
            {
                continue;
            }

            frame.Data.Should().NotContain(outcome.LoserTag, "the conflicted edit must never commit or broadcast");
            if (frame.Data.Contains(outcome.WinnerTag, StringComparison.Ordinal))
            {
                return frame;
            }
        }

        throw new EndOfStreamException($"Feature stream closed before winner '{outcome.WinnerTag}' arrived.");
    }

    private static async Task WaitUntilLiveAsync(RealtimeSubscription subscription, CancellationToken ct)
    {
        while (!subscription.IsLive)
        {
            await Task.Delay(15, ct);
        }
    }

    private static async Task WarmPresencePathAsync(PresenceWarmup warmup, CancellationToken ct)
    {
        warmup.ProviderA.Enqueue(new RealtimeEventDraft(
            RealtimeFamily.CollabPresence, warmup.Scope, "joined",
            JsonSerializer.SerializeToElement(new { actor = "warmup" }), CoalesceKey: "warmup"));
        var warm = await ReadNextPresenceEventAsync(warmup.ReaderB, ct);
        warm.Kind.Should().Be("joined");
    }

    private static void EnqueueCoalescedCursor(IRealtimeFanoutProvider providerA, string scope)
    {
        for (var x = 1; x <= 3; x++)
        {
            providerA.Enqueue(new RealtimeEventDraft(
                RealtimeFamily.CollabPresence,
                scope,
                "cursor-moved",
                JsonSerializer.SerializeToElement(new { actor = "alice", x }),
                CoalesceKey: "alice:cursor"));
        }
    }

    private static async Task<RealtimeEvent> ReadUntilFinalCursorAsync(
        ChannelReader<RealtimeDelivery> reader, string scope, CancellationToken ct)
    {
        var lastX = 0;
        while (true)
        {
            var next = await ReadNextPresenceEventAsync(reader, ct);
            next.ScopeKey.Should().Be(scope);
            next.Kind.Should().Be("cursor-moved");
            var x = next.Payload.GetProperty("x").GetInt32();
            x.Should().BeGreaterThan(lastX);
            lastX = x;
            if (x == 3)
            {
                return next;
            }
        }
    }

    private static async Task<RealtimeEvent> ReadNextPresenceEventAsync(
        ChannelReader<RealtimeDelivery> reader, CancellationToken ct)
    {
        while (true)
        {
            var delivery = await reader.ReadAsync(ct);
            if (delivery is RealtimeDelivery.Event item)
            {
                return item.Value;
            }
        }
    }
}
