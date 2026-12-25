// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.WebSockets;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Streaming;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Streaming;

public sealed partial class FeatureStreamEndpointsTests
{
    private const string StreamAddress = "ws://localhost/api/v1/streaming/features";

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_ResumedSubscription_ReceivesEachLaterChangeOnceAndNoEarlierOne()
    {
        // More changes than the recent-event memory of a session holds.
        const int lastStored = 200;
        const int resumeAfter = 50;
        var log = new FakeFeatureChangeEventStore();
        for (var id = 1; id <= lastStored; id++)
        {
            log.Append(LayerChange(layerId: 0, objectId: id));
        }

        var store = new ActivationSweepChangeStore(log, hold: TimeSpan.FromMilliseconds(500));
        await using var fixture = CreateSweepFixture(store, sweepInterval: "00:00:00.050");
        await fixture.InitializeAsync();
        store.Sessions = fixture.GetService<FeatureStreamSessionManager>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = await ConnectAsync(fixture, "", timeout.Token);
        await SendWebSocketJsonAsync(socket,
            $$"""{"type":"subscribe","subscriptionId":"resumed","layerId":0,"cursor":"features:{{resumeAfter}}"}""",
            timeout.Token);
        await store.Released.WaitAsync(timeout.Token);
        var last = log.Append(LayerChange(layerId: 0, objectId: lastStored + 1));

        var received = await ReadChangesThroughAsync(socket, last.Cursor, timeout.Token);

        received.Select(CursorOf).Should().Equal(
            Enumerable.Range(resumeAfter + 1, lastStored + 1 - resumeAfter).Select(value => (long)value));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_FirstReplayFails_SubscriptionIsNeverSwept()
    {
        var log = new FakeFeatureChangeEventStore();
        log.Append(LayerChange(layerId: 0, objectId: 1));
        var requested = log.Append(LayerChange(layerId: 0, objectId: 2)).Cursor;
        var store = new FailingReplayChangeStore(log, failAt: requested);
        await using var fixture = CreateSweepFixture(store, sweepInterval: "00:00:00.050");
        await fixture.InitializeAsync();
        store.Sessions = fixture.GetService<FeatureStreamSessionManager>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = await ConnectAsync(fixture, "", timeout.Token);

        await SendWebSocketJsonAsync(socket,
            $$"""{"type":"subscribe","subscriptionId":"resumed","layerId":0,"cursor":"features:{{requested}}"}""",
            timeout.Token);

        (await store.SweptAtEnd.WaitAsync(timeout.Token)).Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_ChangeMissedByTheBroadcast_IsSentOnceAfterALaterLiveChange()
    {
        var log = new FakeFeatureChangeEventStore();
        await using var fixture = CreateSweepFixture(log, sweepInterval: "00:00:01");
        await fixture.InitializeAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = await ConnectAsync(fixture, "", timeout.Token);
        await SubscribeAsync(socket, """{"type":"subscribe","subscriptionId":"live","layerId":0}""", timeout.Token);

        var missed = log.Append(LayerChange(layerId: 0, objectId: 1));
        var live = log.Append(LayerChange(layerId: 0, objectId: 2));
        fixture.GetService<FeatureStreamSessionManager>()
            .Broadcast(FeatureStreamMessage.Data(FeatureStreamPublisher.ToEnvelope(live)));
        var received = await ReadChangesThroughAsync(socket, missed.Cursor, timeout.Token);
        var last = log.Append(LayerChange(layerId: 0, objectId: 3));
        received.AddRange(await ReadChangesThroughAsync(socket, last.Cursor, timeout.Token));

        received.Select(CursorOf).Should().BeEquivalentTo([missed.Cursor, live.Cursor, last.Cursor]);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_AdministratorSubscribedToOneLayer_ReceivesOnlyThatLayerOnce()
    {
        await StartDefaultApplicationAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = await ConnectAsync(_fixture, "", timeout.Token);
        await SubscribeAsync(socket, """{"type":"subscribe","subscriptionId":"one-layer","layerId":0}""", timeout.Token);

        await _fixture.AppendChangeAsync(LayerChange(layerId: 1, objectId: 1), timeout.Token);
        var wanted = await _fixture.AppendChangeAsync(LayerChange(layerId: 0, objectId: 2), timeout.Token);
        await _fixture.AppendChangeAsync(LayerChange(layerId: 1, objectId: 3), timeout.Token);

        var received = await ReadChangesUntilQuietAsync(socket, TimeSpan.FromSeconds(3));
        received.Should().ContainSingle();
        CursorOf(received[0]).Should().Be(wanted.Cursor);
        received[0].GetProperty("subscriptionId").GetString().Should().Be("one-layer");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_EveryLayerSubscription_IsRequestedAndRemovedByTheClient()
    {
        await StartDefaultApplicationAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = await ConnectAsync(_fixture, "", timeout.Token);
        await SubscribeAsync(socket, """{"type":"subscribe","subscriptionId":"every-layer"}""", timeout.Token);

        await _fixture.AppendChangeAsync(LayerChange(layerId: 1, objectId: 1), timeout.Token);
        var last = await _fixture.AppendChangeAsync(LayerChange(layerId: 0, objectId: 2), timeout.Token);
        var received = await ReadChangesThroughAsync(socket, last.Cursor, timeout.Token);
        received.Select(frame => frame.GetProperty("layerId").GetInt32()).Should().Equal(1, 0);

        await SendWebSocketJsonAsync(socket, """{"type":"unsubscribe","subscriptionId":"every-layer"}""", timeout.Token);
        (await ReceiveWebSocketJsonAsync(socket, timeout.Token)).GetProperty("status").GetString().Should().Be("unsubscribed");
        await _fixture.AppendChangeAsync(LayerChange(layerId: 0, objectId: 3), timeout.Token);
        (await ReadChangesUntilQuietAsync(socket, TimeSpan.FromSeconds(3))).Should().BeEmpty();
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/streaming/features")]
    [InlineData("")]
    [InlineData("?layers=0")]
    public async Task WebSocket_LiveSubscription_AnnouncesThePositionItStartsAfter(string query)
    {
        await StartDefaultApplicationAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var before = await _fixture.AppendChangeAsync(LayerChange(layerId: 0, objectId: 1), timeout.Token);
        string start;
        using (var socket = await ConnectAsync(_fixture, query, timeout.Token))
        {
            var subscribed = query.Length == 0
                ? await SubscribeAsync(socket, """{"type":"subscribe","subscriptionId":"live","layerId":0}""", timeout.Token)
                : await ReceiveWebSocketJsonAsync(socket, timeout.Token);
            subscribed.GetProperty("status").GetString().Should().Be("subscribed");
            CursorOf(subscribed).Should().Be(before.Cursor);
            start = subscribed.GetProperty("resumeCursor").GetString()!;
            start.Should().Be($"features:{before.Cursor}");
            socket.Abort();
        }

        var whileAway = await _fixture.AppendChangeAsync(LayerChange(layerId: 0, objectId: 2), timeout.Token);
        using var resumed = await ConnectAsync(_fixture, "", timeout.Token);
        await SendWebSocketJsonAsync(resumed,
            $$"""{"type":"subscribe","subscriptionId":"live","layerId":0,"cursor":"{{start}}"}""", timeout.Token);
        var received = await ReadChangesThroughAsync(resumed, whileAway.Cursor, timeout.Token);
        received.Select(CursorOf).Should().Equal(whileAway.Cursor);
    }

    private static FeatureChangeEventRequest LayerChange(int layerId, long objectId) => new()
    {
        ServiceId = "test",
        LayerId = layerId,
        ObjectId = objectId,
        Operation = "insert",
        Protocol = "rest",
        RequestId = $"control-subscription-{layerId}-{objectId}"
    };

    private static WebAppFixture CreateSweepFixture(IFeatureChangeEventStore store, string sweepInterval)
        => new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IFeatureChangeEventStore>(store)
            .ConfigureWebHost(builder => builder.UseSetting("FeatureStreaming:CrossNodeSyncInterval", sweepInterval))
            .WithoutRealtimeRelay();

    private static async Task<WebSocket> ConnectAsync(WebAppFixture fixture, string query, CancellationToken cancellationToken)
    {
        var socket = await fixture.CreateWebSocketClient().ConnectAsync(new Uri(StreamAddress + query), cancellationToken);
        (await ReceiveWebSocketJsonAsync(socket, cancellationToken)).GetProperty("status").GetString().Should().Be("connected");
        return socket;
    }

    private static async Task<JsonElement> SubscribeAsync(WebSocket socket, string frame, CancellationToken cancellationToken)
    {
        await SendWebSocketJsonAsync(socket, frame, cancellationToken);
        var answer = await ReceiveWebSocketJsonAsync(socket, cancellationToken);
        answer.GetProperty("status").GetString().Should().Be("subscribed");
        return answer;
    }

    private static long CursorOf(JsonElement frame) => frame.GetProperty("cursor").GetInt64();

    private static async Task<List<JsonElement>> ReadChangesThroughAsync(
        WebSocket socket, long lastCursor, CancellationToken cancellationToken)
    {
        var changes = new List<JsonElement>();
        while (changes.Count == 0 || CursorOf(changes[^1]) != lastCursor)
        {
            var frame = await ReceiveWebSocketJsonAsync(socket, cancellationToken);
            if (IsFeatureChangeFrame(frame))
            {
                changes.Add(frame);
            }
        }

        return changes;
    }

    // Ends the socket: a cancelled receive aborts it.
    private static async Task<List<JsonElement>> ReadChangesUntilQuietAsync(WebSocket socket, TimeSpan window)
    {
        using var end = new CancellationTokenSource(window);
        var changes = new List<JsonElement>();
        try
        {
            while (true)
            {
                var frame = await ReceiveWebSocketJsonAsync(socket, end.Token);
                if (IsFeatureChangeFrame(frame))
                {
                    changes.Add(frame);
                }
            }
        }
        catch (OperationCanceledException) when (end.IsCancellationRequested)
        {
            return changes;
        }
    }
}
