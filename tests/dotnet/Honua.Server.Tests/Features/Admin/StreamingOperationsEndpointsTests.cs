// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class StreamingOperationsEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        const string migrationResource = "Honua.Server.Migrations.158_CreateRealtimeEventLog.sql";
        await using var stream = typeof(Program).Assembly.GetManifestResourceStream(migrationResource)
            ?? throw new InvalidOperationException($"Embedded migration '{migrationResource}' was not found.");
        using var reader = new StreamReader(stream);
        var migration = (await reader.ReadToEndAsync()).Replace("$HonuaSchema$", "\"honua\"", StringComparison.Ordinal);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(migration);
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/streaming/subscribers")]
    public async Task ListSubscribers_WhenNone_ReturnsEmptyList()
    {
        var response = await _client.GetAsync("/api/v1/admin/operations/streaming/subscribers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = root.GetProperty("data");
        data.GetProperty("subscriberCount").GetInt32().Should().Be(0);
        data.GetProperty("subscribers").GetArrayLength().Should().Be(0);
        data.TryGetProperty("generatedAt", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/streaming/alerts")]
    public async Task StreamAlerts_WithoutWebSocketUpgrade_Returns400()
    {
        var response = await _client.GetAsync("/api/v1/admin/operations/streaming/alerts");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/streaming/subscribers")]
    public async Task ListSubscribers_AfterSubscribe_ReturnsSubscriberInfo()
    {
        var broadcaster = _fixture.GetService<Honua.Alerts.RealtimeAlertNotificationBroadcaster>();
        using var sub = await broadcaster.SubscribeAsync(
            (_, _, _) => Task.CompletedTask,
            new SubscriptionOptions("test-client"));

        var response = await _client.GetAsync("/api/v1/admin/operations/streaming/subscribers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("subscriberCount").GetInt32().Should().BeGreaterOrEqualTo(1);

        var subscribers = data.GetProperty("subscribers");
        subscribers.GetArrayLength().Should().BeGreaterOrEqualTo(1);

        var subscriber = subscribers[0];
        subscriber.TryGetProperty("subscriberId", out _).Should().BeTrue();
        subscriber.TryGetProperty("connectedAt", out _).Should().BeTrue();
        subscriber.GetProperty("clientLabel").GetString().Should().Be("test-client");
        subscriber.GetProperty("durationSeconds").GetDouble().Should().BeGreaterOrEqualTo(0);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/operations/streaming/subscribers/{subscriberId}")]
    public async Task DisconnectSubscriber_ConnectedWebSocket_ClosesAndRemovesSubscriber()
    {
        const string clientLabel = "disconnect-test";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = _fixture.CreateWebSocketClient();
        var configureRequest = client.ConfigureRequest;
        client.ConfigureRequest = request =>
        {
            configureRequest?.Invoke(request);
            request.Headers["X-API-Key"] = WebAppFixture.SharedAdminPassword;
        };
        using var socket = await client.ConnectAsync(
            new Uri($"ws://localhost/api/v1/admin/operations/streaming/alerts?clientLabel={clientLabel}"), timeout.Token);

        var broadcaster = _fixture.GetService<Honua.Alerts.RealtimeAlertNotificationBroadcaster>();
        // The upgrade can complete before the alert subscriber has registered.
        var subscriberId = broadcaster.GetSubscriptions().SingleOrDefault(s => s.ClientLabel == clientLabel)?.SubscriberId;
        while (subscriberId is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
            subscriberId = broadcaster.GetSubscriptions().SingleOrDefault(s => s.ClientLabel == clientLabel)?.SubscriberId;
        }

        using var response = await _client.DeleteAsync(
            $"/api/v1/admin/operations/streaming/subscribers/{subscriberId}", timeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[256]), timeout.Token);
        close.MessageType.Should().Be(WebSocketMessageType.Close);
        close.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
        close.CloseStatusDescription.Should().Be("Subscription disconnected.");
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);

        using var verifyResponse = await _client.GetAsync("/api/v1/admin/operations/streaming/subscribers", timeout.Token);
        verifyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var verifyDoc = JsonDocument.Parse(await verifyResponse.Content.ReadAsStringAsync(timeout.Token));
        var remaining = verifyDoc.RootElement.GetProperty("data").GetProperty("subscribers");
        remaining.EnumerateArray()
            .Any(s => s.GetProperty("subscriberId").GetGuid() == subscriberId.Value)
            .Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/operations/streaming/subscribers/{subscriberId}")]
    public async Task DisconnectSubscriber_UnknownId_Returns404()
    {
        var unknownId = Guid.NewGuid();
        var response = await _client.DeleteAsync(
            $"/api/v1/admin/operations/streaming/subscribers/{unknownId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
