// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.TestKit;

namespace Honua.Server.Tests.Features.Streaming;

// Client recovery end to end: a stale or fabricated cursor yields one typed reset and one complete
// replacement snapshot, the snapshot cursor resumes as plain deltas, and a change committed while
// replay hands off to live delivery arrives exactly once.
public sealed partial class FeatureStreamEndpointsTests
{
    private const int RetainedEventCount = 3;
    private const int AppendedEventCount = 10;

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_CursorAheadOfHead_SendsInvalidCursorResetThenSnapshot()
    {
        var fixture = await _host.GetVariantAsync("retention-window-50-60", CreateRetentionWindowFixture);
        using var client = fixture.CreateAdminClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var recovery = await ReadSseRecoveryAsync(client, "features:999", timeout.Token);

        recovery.ResetReasons.Should().Equal("cursor-invalid");
        recovery.SnapshotCursor.Should().Be("features:60");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_CursorAheadOfHead_SendsInvalidCursorReset()
    {
        var fixture = await _host.GetVariantAsync("retention-window-50-60", CreateRetentionWindowFixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = await fixture.CreateWebSocketClient().ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?layers=0&cursor=features:999"), timeout.Token);

        var reset = await ReadWebSocketAfterStatusesAsync(socket, timeout.Token);

        reset.GetProperty("type").GetString().Should().Be("reset");
        reset.GetProperty("reason").GetString().Should().Be("cursor-invalid");
        reset.GetProperty("head").GetString().Should().Be("features:60");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_SameExpiredCursorTwice_EachReconnectRebaselinesOnceThenResumesAsDeltas()
    {
        var store = TrimmedStore();
        await using var fixture = await StartStoreFixtureAsync(store);
        using var client = fixture.CreateAdminClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var first = await ReadSseRecoveryAsync(client, "features:1", timeout.Token);
        var second = await ReadSseRecoveryAsync(client, "features:1", timeout.Token);

        first.ResetReasons.Should().Equal("retention");
        second.Should().BeEquivalentTo(first, "retrying the same stale cursor is answered the same way, not with a loop or EOF");
        first.SnapshotCursor.Should().Be($"features:{AppendedEventCount}");

        var next = AppendLayerZeroChange(store, AppendedEventCount + 1);
        using var resumed = await OpenSseAsync(client, first.SnapshotCursor, timeout.Token);
        (await ReadSseFeatureChangesAsync(resumed, next.ObjectId, timeout.Token)).Should().Equal(next.ObjectId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_ChangeCommittedDuringReplay_IsDeliveredOnceInCursorOrder()
    {
        var store = new FakeFeatureChangeEventStore();
        AppendLayerZeroChange(store, 1);
        AppendLayerZeroChange(store, 2);
        AppendLayerZeroChange(store, 3);
        await using var fixture = await StartStoreFixtureAsync(store);
        using var client = fixture.CreateAdminClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        store.QueryCompleted = () =>
        {
            store.QueryCompleted = null;
            AppendLayerZeroChange(store, 4);
        };

        using var stream = await OpenSseAsync(client, "features:1", timeout.Token);
        var delivered = await ReadSseFeatureChangesAsync(stream, 4, timeout.Token);

        delivered.Should().Equal([2L, 3L, 4L], "replayed changes and the one committed during the handoff each arrive once");
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        quiet.CancelAfter(TimeSpan.FromSeconds(2));
        (await DrainSseFeatureChangesAsync(stream, quiet.Token)).Should().BeEmpty("no change is delivered a second time");
    }

    private static FakeFeatureChangeEventStore TrimmedStore()
    {
        var store = new FakeFeatureChangeEventStore(RetainedEventCount);
        for (var objectId = 1; objectId <= AppendedEventCount; objectId++)
        {
            AppendLayerZeroChange(store, objectId);
        }

        return store;
    }

    private static FeatureChangeEvent AppendLayerZeroChange(FakeFeatureChangeEventStore store, long objectId)
        => store.Append(new FeatureChangeEventRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ObjectId = objectId,
            Operation = "update",
            Protocol = "rest",
            RequestId = $"resume-qualification-{objectId}"
        });

    private static async Task<WebAppFixture> StartStoreFixtureAsync(FakeFeatureChangeEventStore store)
    {
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IFeatureChangeEventStore>(store)
            .WithoutRealtimeRelay();
        await fixture.InitializeAsync();
        return fixture;
    }

    private static async Task<SseRecovery> ReadSseRecoveryAsync(HttpClient client, string cursor, CancellationToken cancellationToken)
    {
        using var reader = await OpenSseAsync(client, cursor, cancellationToken);
        var resets = new List<string>();
        var snapshotsBegun = 0;
        SseEvent frame;
        do
        {
            frame = await ReadNextSseEventAsync(reader, cancellationToken);
            if (frame.EventName == "reset")
            {
                resets.Add(frame.Data.GetProperty("reason").GetString()!);
            }

            snapshotsBegun += frame.EventName == "snapshot-begin" ? 1 : 0;
        }
        while (frame.EventName != "snapshot-end");

        snapshotsBegun.Should().Be(1, "exactly one replacement snapshot precedes deltas");
        frame.Data.GetProperty("complete").GetBoolean().Should().BeTrue();
        return new SseRecovery(resets, $"features:{frame.Data.GetProperty("cursor").GetInt64()}");
    }

    private static async Task<List<long>> ReadSseFeatureChangesAsync(
        StreamReader reader, long untilObjectId, CancellationToken cancellationToken)
    {
        var objectIds = new List<long>();
        while (!objectIds.Contains(untilObjectId))
        {
            var frame = await ReadNextSseEventAsync(reader, cancellationToken);
            frame.EventName.Should().NotBe("reset", "a cursor inside the retained window resumes without a reset");
            if (frame.EventName == "feature-change")
            {
                objectIds.Add(frame.Data.GetProperty("objectId").GetInt64());
            }
        }

        return objectIds;
    }

    private static async Task<List<long>> DrainSseFeatureChangesAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var objectIds = new List<long>();
        try
        {
            while (true)
            {
                var frame = await ReadNextSseEventAsync(reader, cancellationToken);
                if (frame.EventName == "feature-change")
                {
                    objectIds.Add(frame.Data.GetProperty("objectId").GetInt64());
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return objectIds;
        }
    }

    private static async Task<StreamReader> OpenSseAsync(HttpClient client, string cursor, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/streaming/features?layers=0&cursor={cursor}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        return new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    private sealed record SseRecovery(IReadOnlyList<string> ResetReasons, string SnapshotCursor);
}
