// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.WebSockets;
using FluentAssertions;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Streaming;

public sealed partial class FeatureStreamEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_DefaultSubscription_DeliversLowerCursorArrivingAfterHigherCursorExactlyOnce()
    {
        await StartDefaultApplicationAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        var eventStore = _fixture.GetService<IFeatureChangeEventStore>();

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?clientLabel=sse-out-of-order");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);
        var status = await ReadNextSseEventAsync(reader, cts.Token);
        status.EventName.Should().Be("status");
        await WaitForSessionAsync(sessionManager, "sse-out-of-order", cts.Token);

        var (higher, lower, sentinel) = await BroadcastOutOfOrderPairWithDuplicateAsync(sessionManager, eventStore, cts.Token);
        var delivered = new List<string>();
        while (true)
        {
            var sseEvent = await ReadNextSseEventAsync(reader, cts.Token);
            if (sseEvent.EventName != "feature-change")
            {
                continue;
            }

            var eventId = sseEvent.Data.GetProperty("eventId").GetString()!;
            if (eventId == sentinel.EventId)
            {
                break;
            }

            delivered.Add(eventId);
        }

        AssertOutOfOrderDelivery(delivered, higher, lower);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_DefaultSubscription_DeliversLowerCursorArrivingAfterHigherCursorExactlyOnce()
    {
        await StartDefaultApplicationAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        var eventStore = _fixture.GetService<IFeatureChangeEventStore>();

        var wsClient = _fixture.CreateWebSocketClient();
        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?layers=0&clientLabel=ws-out-of-order"),
            cts.Token);
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        await WaitForSessionAsync(sessionManager, "ws-out-of-order", cts.Token);

        var (higher, lower, sentinel) = await BroadcastOutOfOrderPairWithDuplicateAsync(sessionManager, eventStore, cts.Token);
        var delivered = new List<string>();
        while (true)
        {
            var frame = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            if (!IsFeatureChangeFrame(frame))
            {
                continue;
            }

            var eventId = frame.GetProperty("eventId").GetString()!;
            if (eventId == sentinel.EventId)
            {
                break;
            }

            delivered.Add(eventId);
        }

        AssertOutOfOrderDelivery(delivered, higher, lower);
    }

    private static async Task<(FeatureStreamEnvelope Higher, FeatureStreamEnvelope Lower, FeatureStreamEnvelope Sentinel)> BroadcastOutOfOrderPairWithDuplicateAsync(
        FeatureStreamSessionManager sessionManager,
        IFeatureChangeEventStore eventStore,
        CancellationToken cancellationToken)
    {
        // Synthetic cursors far above the durable head so no stored event collides with them.
        var head = await eventStore.GetCurrentCursorAsync(cancellationToken);
        var higher = CreateOutOfOrderEnvelope(head + 1_000_106, "higher");
        var lower = CreateOutOfOrderEnvelope(head + 1_000_105, "lower");
        var sentinel = CreateOutOfOrderEnvelope(head + 1_000_107, "sentinel");

        // B (higher cursor) reaches the session first; A (lower cursor) arrives afterwards.
        sessionManager.Broadcast(FeatureStreamMessage.Data(higher));
        sessionManager.Broadcast(FeatureStreamMessage.Data(lower));

        // A true duplicate (same event id and cursor), e.g. a cross-node echo.
        sessionManager.Broadcast(FeatureStreamMessage.Data(higher));
        // Sentinel marks completion of the FIFO channel drain for all three prior frames.
        sessionManager.Broadcast(FeatureStreamMessage.Data(sentinel));
        return (higher, lower, sentinel);
    }

    private static FeatureStreamEnvelope CreateOutOfOrderEnvelope(long cursor, string label) => new()
    {
        EventId = $"out-of-order-{label}-{Guid.NewGuid():N}",
        Cursor = cursor,
        Timestamp = DateTimeOffset.UtcNow,
        ServiceId = "test",
        LayerId = 0,
        ObjectId = cursor,
        Operation = "insert",
        Protocol = "rest",
        RequestId = $"req-out-of-order-{label}"
    };

    private static void AssertOutOfOrderDelivery(
        IReadOnlyList<string> delivered,
        FeatureStreamEnvelope higher,
        FeatureStreamEnvelope lower)
    {
        delivered.Count(id => id == higher.EventId).Should().Be(
            1,
            "the higher-cursor frame is delivered once and its duplicate is dropped");
        delivered.Count(id => id == lower.EventId).Should().Be(
            1,
            "a lower-cursor frame that arrives after a higher cursor was never delivered and must not be fenced out (#6104)");
    }
}
