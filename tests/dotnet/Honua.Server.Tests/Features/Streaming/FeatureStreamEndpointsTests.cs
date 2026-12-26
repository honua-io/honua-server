// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using System.Security.Claims;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using NSubstitute;
using System.Net.WebSockets;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Helpers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Streaming;

[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.Streaming)]
public sealed partial class FeatureStreamEndpointsTests : IClassFixture<FeatureStreamProHost>, IAsyncLifetime
{
    private readonly FeatureStreamProHost _host;
    private WebAppFixture _fixture => _host.Fixture;
    private HttpClient _client = null!;
    private bool _defaultApplicationStarted;

    public FeatureStreamEndpointsTests(FeatureStreamProHost host)
    {
        _host = host;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    private Task StartDefaultApplicationAsync()
    {
        if (_defaultApplicationStarted)
        {
            return Task.CompletedTask;
        }

        // The host is already up. Drop sessions left by the previous case.
        _host.ResetBetweenTests();
        _defaultApplicationStarted = true;
        _client = _fixture.CreateAdminClient();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        if (_defaultApplicationStarted)
        {
            _client.Dispose();
        }

        return Task.CompletedTask;
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task Sse_SubscriberPolicies_Live_HidesRowsAndFields() => VerifySubscriberPoliciesAsync(false, false);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task Sse_SubscriberPolicies_Replay_HidesRowsAndFields() => VerifySubscriberPoliciesAsync(false, true);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task WebSocket_SubscriberPolicies_Live_HidesRowsAndFields() => VerifySubscriberPoliciesAsync(true, false);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task WebSocket_SubscriberPolicies_Replay_HidesRowsAndFields() => VerifySubscriberPoliciesAsync(true, true);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task Sse_SubscriberPolicies_Live_FieldMaskOnly() => VerifySubscriberPoliciesAsync(false, false, false);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task Sse_SubscriberPolicies_Replay_FieldMaskOnly() => VerifySubscriberPoliciesAsync(false, true, false);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task WebSocket_SubscriberPolicies_Live_FieldMaskOnly() => VerifySubscriberPoliciesAsync(true, false, false);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task WebSocket_SubscriberPolicies_Replay_FieldMaskOnly() => VerifySubscriberPoliciesAsync(true, true, false);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task Sse_SubscriberPolicies_SnapshotHandoff_HidesFields() => VerifySubscriberPoliciesAsync(false, false, restrictRows: false, snapshot: true);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task WebSocket_SubscriberPolicies_SnapshotHandoff_HidesFields() => VerifySubscriberPoliciesAsync(true, false, restrictRows: false, snapshot: true);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_SubscriberPolicies_RowDependentSnapshot_IsRejectedBeforeDelivery()
    {
        var rows = Substitute.For<IRlsPolicyStore>();
        rows.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RlsPolicy[]
            {
                new() { Role = "*", Service = "*", Layer = "*", Attribute = "NAME", ClaimType = ClaimTypes.Role }
            });
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IRlsPolicyStore>(rows);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            foreach (var mode in new[] { "snapshot", "snapshot-then-delta" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/streaming/features?layers=0&mode={mode}");
                request.Headers.Accept.ParseAdd("text/event-stream");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await response.Content.ReadAsStringAsync()).Should().Contain("row-level security");
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private async Task VerifySubscriberPoliciesAsync(bool webSocket, bool replay, bool restrictRows = true, bool snapshot = false)
    {
        // Each case anchors its cursor on its own change, so earlier cases' rows and
        // changes on the shared variant stay out of what it reads.
        var fixture = await _host.GetVariantAsync(
            restrictRows ? "subscriber-policies-rows-and-fields" : "subscriber-policies-fields",
            () => CreateSubscriberPolicyFixture(restrictRows ? [NameRowPolicy] : []));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var writer = fixture.GetService<IFeatureWriter>();
            foreach (var name in new[] { "admin", "forbidden" })
            {
                await writer.CreateAsync(0, Feature.Create(0,
                    new NetTopologySuite.Geometries.Point(1, 1).AsBinary(),
                    new Dictionary<string, object?> { ["name"] = name, ["description"] = "private-rest-value" }.ToImmutableDictionary()), cts.Token);
            }

            using (var restClient = fixture.CreateAdminClient())
            using (var restResponse = await restClient.GetAsync(
                "/rest/services/test/FeatureServer/0/query?where=1%3D1&outFields=*&returnGeometry=false&f=json", cts.Token))
            {
                restResponse.StatusCode.Should().Be(HttpStatusCode.OK);
                using var rest = JsonDocument.Parse(await restResponse.Content.ReadAsStringAsync(cts.Token));
                var features = rest.RootElement.GetProperty("features").EnumerateArray().ToArray();
                features.Should().Contain(feature => feature.GetProperty("attributes").GetProperty("name").GetString() == "admin");
                if (restrictRows)
                {
                    features.Should().OnlyContain(feature => feature.GetProperty("attributes").GetProperty("name").GetString() == "admin");
                }

                rest.RootElement.GetRawText().Should().NotContain("private-rest-value");
            }

            var anchor = await fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = "test",
                LayerId = 0,
                ObjectId = 999,
                Operation = "update",
                Protocol = "rest",
                RequestId = "policy-anchor"
            });
            async Task PublishAsync()
            {
                foreach (var id in restrictRows ? new long[] { 100, 101, 102 } : new long[] { 102 })
                {
                    await fixture.AppendChangeAsync(new FeatureChangeEventRequest
                    {
                        ServiceId = "test",
                        LayerId = 0,
                        ObjectId = id,
                        Operation = id == 101 ? "delete" : "update",
                        Protocol = "rest",
                        RequestId = "policy-change",
                        PropertiesJson = id == 102
                            ? """{"name":"admin","description":"private-value","DESCRIPTION":"private-uppercase"}"""
                            : """{"name":"forbidden","description":"private-row"}""",
                        ChangedAttributes = new Dictionary<string, object?> { ["name"] = "changed", ["description"] = "private-delta", ["DESCRIPTION"] = "private-uppercase-delta" }
                    }, cts.Token);
                }
            }

            if (replay)
            {
                await PublishAsync();
            }

            var position = snapshot ? "mode=snapshot-then-delta" : $"cursor={FeatureStreamCursor.Format(anchor.Cursor)}";
            var path = $"/api/v1/streaming/features?layers=0&{position}&clientLabel=policy-test";
            var sawSnapshot = false;
            void CheckSnapshot(JsonElement frame)
            {
                if (frame.GetProperty("type").GetString() == "snapshot")
                {
                    sawSnapshot = true;
                    frame.GetProperty("complete").GetBoolean().Should().BeTrue();
                    frame.GetRawText().Should().NotContain("private-");
                    if (restrictRows)
                    {
                        frame.GetRawText().Should().NotContain("forbidden");
                    }
                }
            }
            JsonElement delivered;
            if (webSocket)
            {
                using var socket = await fixture.CreateWebSocketClient().ConnectAsync(new Uri("ws://localhost" + path), cts.Token);
                _ = await ReceiveWebSocketJsonAsync(socket, cts.Token);
                if (!replay && !snapshot)
                {
                    await PublishAsync();
                }

                do
                {
                    delivered = await ReceiveWebSocketJsonAsync(socket, cts.Token);
                    CheckSnapshot(delivered);
                    if (snapshot && delivered.GetProperty("type").GetString() == "snapshot")
                    {
                        await PublishAsync();
                    }
                } while (delivered.GetProperty("type").GetString() != "feature-change");
            }
            else
            {
                using var client = fixture.CreateAdminClient();
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Accept.ParseAdd("text/event-stream");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                using var reader = new StreamReader(stream);
                _ = await ReadNextSseEventAsync(reader, cts.Token);
                if (!replay && !snapshot)
                {
                    await PublishAsync();
                }

                SseEvent frame;
                do
                {
                    frame = await ReadNextSseEventAsync(reader, cts.Token);
                    CheckSnapshot(frame.Data);
                    if (snapshot && frame.EventName == "snapshot")
                    {
                        await PublishAsync();
                    }
                } while (frame.EventName != "feature-change");
                delivered = frame.Data;
            }

            if (snapshot)
            {
                sawSnapshot.Should().BeTrue();
            }

            delivered.GetProperty("objectId").GetInt64().Should().Be(102, "hidden updates and deletes must not be delivered");
            delivered.GetProperty("attributes").GetProperty("name").GetString().Should().Be("admin");
            delivered.GetProperty("attributes").EnumerateObject().Select(p => p.Name).Should().Equal("name");
            delivered.GetProperty("changedAttributes").EnumerateObject().Select(p => p.Name).Should().Equal("name");
            delivered.GetRawText().Should().NotContain("private-");
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    private static readonly RlsPolicy NameRowPolicy = new() { Role = "*", Service = "*", Layer = "*", Attribute = "NAME", ClaimType = ClaimTypes.Role };

    private static WebAppFixture CreateSubscriberPolicyFixture(RlsPolicy[] rowPolicies)
    {
        var rows = Substitute.For<IRlsPolicyStore>();
        rows.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(rowPolicies);
        var fields = Substitute.For<IFieldMaskPolicyStore>();
        fields.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new FieldMaskPolicy[]
            {
                new() { Role = "*", Service = "*", Layer = "*", Attribute = "description" }
            });
        return new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IRlsPolicyStore>(rows)
            .ReplaceService<IFieldMaskPolicyStore>(fields);
    }

    // ─── AC: Client can open a WebSocket connection ─────────────────────

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_Connect_AcceptsAndReceivesMessages()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?clientLabel=ws-test"),
            cts.Token);

        ws.State.Should().Be(WebSocketState.Open);
        var connected = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        connected.GetProperty("type").GetString().Should().Be("status");
        connected.GetProperty("status").GetString().Should().Be("connected");

        // Allow the handler to register the session after accepting the upgrade.
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        await WaitForSessionAsync(sessionManager, "ws-test", cts.Token);

        sessionManager.GetSessions().Should().Contain(s => s.ClientLabel == "ws-test" && s.Transport == "WebSocket");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_SubscribeThenUnsubscribe_ReturnsStatusFrames()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?clientLabel=ws-sub-test"),
            cts.Token);

        // Bare WebSocket clients get a status frame first; explicit subscriptions
        // are added through control messages.
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"layer-zero","layerId":0}""", cts.Token);
        var subscribed = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        subscribed.GetProperty("type").GetString().Should().Be("status");
        subscribed.GetProperty("status").GetString().Should().Be("subscribed");
        subscribed.GetProperty("subscriptionId").GetString().Should().Be("layer-zero");

        await SendWebSocketJsonAsync(ws, """{"type":"unsubscribe","subscriptionId":"layer-zero"}""", cts.Token);
        var unsubscribed = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        unsubscribed.GetProperty("type").GetString().Should().Be("status");
        unsubscribed.GetProperty("status").GetString().Should().Be("unsubscribed");
        unsubscribed.GetProperty("subscriptionId").GetString().Should().Be("layer-zero");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_OversizedControlFrame_ReturnsErrorAndCloses()
    {
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["FeatureStreaming:MaxControlFrameBytes"] = "256"
                    });
                });
            });

        await fixture.InitializeAsync();
        try
        {
            var wsClient = fixture.CreateWebSocketClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            using var ws = await wsClient.ConnectAsync(
                new Uri("ws://localhost/api/v1/streaming/features?clientLabel=oversize-test"),
                cts.Token);

            // Drain the connect status frame.
            _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

            // Build a control frame >256 bytes by padding subscriptionId.
            var pad = new string('x', 512);
            var oversized = $$"""{"type":"subscribe","subscriptionId":"{{pad}}","layerId":0}""";
            await SendWebSocketJsonAsync(ws, oversized, cts.Token);

            // Server must respond with a control-frame-too-large error.
            var error = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            error.GetProperty("type").GetString().Should().Be("error");
            error.GetProperty("code").GetString().Should().Be("control-frame-too-large");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_SubscriptionLimit_RejectsExcessSubscribesWithError()
    {
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["FeatureStreaming:MaxSubscriptionsPerSession"] = "2"
                    });
                });
            });

        await fixture.InitializeAsync();
        try
        {
            var wsClient = fixture.CreateWebSocketClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            using var ws = await wsClient.ConnectAsync(
                new Uri("ws://localhost/api/v1/streaming/features?clientLabel=cap-test"),
                cts.Token);

            // Drain the connect status frame.
            _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

            // Two ids fill the slots.
            await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"sub-1","layerId":0}""", cts.Token);
            (await ReceiveWebSocketJsonAsync(ws, cts.Token)).GetProperty("status").GetString().Should().Be("subscribed");
            await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"sub-2","layerId":0}""", cts.Token);
            (await ReceiveWebSocketJsonAsync(ws, cts.Token)).GetProperty("status").GetString().Should().Be("subscribed");

            // Third new id is rejected with a typed error.
            await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"sub-3","layerId":0}""", cts.Token);
            var error = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            error.GetProperty("type").GetString().Should().Be("error");
            error.GetProperty("code").GetString().Should().Be("subscription-limit-reached");

            // Connection stays open; replacing an existing id still works.
            await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"sub-1","layerId":0}""", cts.Token);
            (await ReceiveWebSocketJsonAsync(ws, cts.Token)).GetProperty("status").GetString().Should().Be("subscribed");

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_OversizedSubscriptionId_ReturnsErrorAndStaysOpen()
    {
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["FeatureStreaming:MaxSubscriptionIdLength"] = "16"
                    });
                });
            });

        await fixture.InitializeAsync();
        try
        {
            var wsClient = fixture.CreateWebSocketClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            using var ws = await wsClient.ConnectAsync(
                new Uri("ws://localhost/api/v1/streaming/features?clientLabel=long-id-test"),
                cts.Token);

            _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

            var longId = new string('a', 64);
            await SendWebSocketJsonAsync(ws, $$"""{"type":"subscribe","subscriptionId":"{{longId}}","layerId":0}""", cts.Token);
            var error = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            error.GetProperty("type").GetString().Should().Be("error");
            error.GetProperty("code").GetString().Should().Be("invalid-subscription-id");

            // Connection stays open; a sanely-sized id still works.
            await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"ok","layerId":0}""", cts.Token);
            (await ReceiveWebSocketJsonAsync(ws, cts.Token)).GetProperty("status").GetString().Should().Be("subscribed");

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_TwoSubscriptionsMatchingSameEvent_DeliversBothFrames()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?clientLabel=multi-sub-test"),
            cts.Token);

        // Drain the connect status frame.
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        // Subscribe twice to the same layer with two distinct subscription ids.
        await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"sub-a","layerId":0}""", cts.Token);
        var subscribedA = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        subscribedA.GetProperty("status").GetString().Should().Be("subscribed");

        await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"sub-b","layerId":0}""", cts.Token);
        var subscribedB = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        subscribedB.GetProperty("status").GetString().Should().Be("subscribed");

        // Publish one event matching both subscriptions.
        const string serviceId = "test";
        await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = serviceId,
            LayerId = 0,
            ObjectId = 1,
            Operation = "insert",
            Protocol = "rest",
            RequestId = "req-multi-sub"
        });

        var deliveredSubscriptions = new HashSet<string>(StringComparer.Ordinal);
        var deliveredEventId = (string?)null;
        while (!deliveredSubscriptions.Contains("sub-a") || !deliveredSubscriptions.Contains("sub-b"))
        {
            cts.Token.ThrowIfCancellationRequested();
            var frame = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            if (frame.GetProperty("type").GetString() != "feature-change")
            {
                continue;
            }

            if (frame.GetProperty("serviceId").GetString() != serviceId)
            {
                continue;
            }

            deliveredEventId ??= frame.GetProperty("eventId").GetString();
            deliveredSubscriptions.Add(frame.GetProperty("subscriptionId").GetString()!);
        }

        deliveredSubscriptions.Should().Contain("sub-a").And.Contain("sub-b");
        Assert.NotNull(deliveredEventId);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_QueuedFrames_AfterUnsubscribe_AreNotDelivered()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?layers=0&clientLabel=stale-after-unsub"),
            cts.Token);

        // Drain the connect status frame and the subscribed frame of the query-string subscription.
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"sub-fence","layerId":0}""", cts.Token);
        (await ReceiveWebSocketJsonAsync(ws, cts.Token)).GetProperty("status").GetString().Should().Be("subscribed");

        // Unsubscribe before any matching events fire so the dedup state for
        // sub-fence is still empty, but the subscription's generation has
        // already been pinned by the live broadcaster's match snapshot.
        await SendWebSocketJsonAsync(ws, """{"type":"unsubscribe","subscriptionId":"sub-fence"}""", cts.Token);
        (await ReceiveWebSocketJsonAsync(ws, cts.Token)).GetProperty("status").GetString().Should().Be("unsubscribed");

        // Publish an event that would have matched sub-fence. Even if the
        // broadcast had raced ahead and queued a frame for sub-fence (the
        // unsubscribe and broadcast are not strongly ordered cross-thread),
        // the writer must drop any queued sub-fence frame as stale-generation.
        const string serviceId = "test";
        await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = serviceId,
            LayerId = 0,
            ObjectId = 1,
            Operation = "insert",
            Protocol = "rest",
            RequestId = "req-stale-fence"
        });

        // The default subscription is still active, so the event
        // is delivered under the default subscriptionId. Receive frames until
        // we see the default delivery for our serviceId; assert no frame for
        // the unsubscribed sub-fence ever arrives.
        var sawDefault = false;
        var sawSubFence = false;
        using var observeCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        observeCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (!sawDefault)
            {
                var frame = await ReceiveWebSocketJsonAsync(ws, observeCts.Token);
                if (frame.GetProperty("type").GetString() != "feature-change")
                {
                    continue;
                }

                if (frame.TryGetProperty("serviceId", out var svc) && svc.GetString() != serviceId)
                {
                    continue;
                }

                var subId = frame.GetProperty("subscriptionId").GetString();
                if (subId == "sub-fence")
                {
                    sawSubFence = true;
                }
                else if (subId == FeatureStreamSessionManager.DefaultSubscriptionId)
                {
                    sawDefault = true;
                }
            }

            // Give the writer a brief window to drain any stale-generation frame
            // (it should be dropped before send).
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            grace.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                while (true)
                {
                    var frame = await ReceiveWebSocketJsonAsync(ws, grace.Token);
                    if (frame.GetProperty("type").GetString() != "feature-change")
                    {
                        continue;
                    }

                    if (!frame.TryGetProperty("serviceId", out var svc) || svc.GetString() != serviceId)
                    {
                        continue;
                    }

                    if (frame.GetProperty("subscriptionId").GetString() == "sub-fence")
                    {
                        sawSubFence = true;
                    }
                }
            }
            catch (OperationCanceledException) when (grace.Token.IsCancellationRequested)
            {
                // Expected — no further frames within the grace window.
            }
        }
        catch (OperationCanceledException) when (observeCts.Token.IsCancellationRequested)
        {
            // Expected — let the assertions below report the actual state.
        }

        sawDefault.Should().BeTrue("the default subscription must still receive the event");
        sawSubFence.Should().BeFalse("frames queued after unsubscribe must be fenced as stale-generation");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_SubscribeWithReservedDefaultId_ReturnsErrorAndStaysOpen()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?layers=0&clientLabel=reserved-default-sub"),
            cts.Token);

        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        // Exact reserved id is rejected with the canonical invalid-subscription-id code.
        await SendWebSocketJsonAsync(
            ws,
            $$"""{"type":"subscribe","subscriptionId":"{{FeatureStreamSessionManager.DefaultSubscriptionId}}","layerId":0}""",
            cts.Token);
        var error = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        error.GetProperty("type").GetString().Should().Be("error");
        error.GetProperty("code").GetString().Should().Be("invalid-subscription-id");
        error.GetProperty("message").GetString().Should().Contain("reserved");

        // Case-insensitive guard: capitalisation variants of the reserved id
        // would create a sibling that looks reserved; reject them too for clarity.
        await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"DEFAULT","layerId":0}""", cts.Token);
        var caseError = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        caseError.GetProperty("code").GetString().Should().Be("invalid-subscription-id");

        // Connection stays open and a non-reserved id still works.
        await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"client-sub","layerId":0}""", cts.Token);
        var subscribed = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        subscribed.GetProperty("status").GetString().Should().Be("subscribed");
        subscribed.GetProperty("subscriptionId").GetString().Should().Be("client-sub");

        // The server-managed default subscription must still be alive — its
        // generation is what onPoll uses, and it must be unchanged across the
        // rejected control frames.
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        await WaitForSessionAsync(sessionManager, "reserved-default-sub", cts.Token);
        var sessionInfo = sessionManager.GetSessions().Single(s => s.ClientLabel == "reserved-default-sub");
        sessionManager.GetDefaultSubscriptionGeneration(sessionInfo.SessionId).Should().BeGreaterThan(0);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    // Regression companion: unsubscribe of the reserved id must be rejected
    // with the same invariant. Without this guard the writer's pinned default-
    // subscription generation would be stranded — every onPoll claim would hit
    // SubscriptionDeliveryClaim.StaleGeneration and silently drop the event.
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_UnsubscribeReservedDefaultId_ReturnsErrorAndPreservesPolling()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?layers=0&clientLabel=reserved-default-unsub"),
            cts.Token);

        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        await SendWebSocketJsonAsync(
            ws,
            $$"""{"type":"unsubscribe","subscriptionId":"{{FeatureStreamSessionManager.DefaultSubscriptionId}}"}""",
            cts.Token);
        var error = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        error.GetProperty("type").GetString().Should().Be("error");
        error.GetProperty("code").GetString().Should().Be("invalid-unsubscribe");
        error.GetProperty("message").GetString().Should().Contain("reserved");

        // Default subscription is still present after the rejection.
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        await WaitForSessionAsync(sessionManager, "reserved-default-unsub", cts.Token);
        var sessionInfo = sessionManager.GetSessions().Single(s => s.ClientLabel == "reserved-default-unsub");
        sessionManager.GetDefaultSubscriptionGeneration(sessionInfo.SessionId).Should().BeGreaterThan(0);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_DefaultSubscription_DoesNotDuplicateStaleQueuedFrameAfterReplay()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();

        // Publish one event so the replay path advances the writer's replayCursor.
        const string serviceId = "test";
        var clientLabel = $"fence-cursor-{Guid.NewGuid():N}";
        var stored = await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = serviceId,
            LayerId = 0,
            ObjectId = 1,
            Operation = "insert",
            Protocol = "rest",
            RequestId = $"req-fence-cursor-replay-{Guid.NewGuid():N}"
        });

        using var ws = await wsClient.ConnectAsync(
            new Uri($"ws://localhost/api/v1/streaming/features?layers=0&clientLabel={clientLabel}&cursor={FeatureStreamCursor.Format(stored.Cursor - 1)}"),
            cts.Token);

        // Drain handshake plus the exact replayed event to confirm replayCursor reached stored.Cursor.
        await WaitForWebSocketCursorAsync(ws, new WebSocketCursorWait(stored.Cursor, serviceId), cts.Token);

        // Locate the session we connected with so we can stage a synthetic broadcast.
        await WaitForSessionAsync(sessionManager, clientLabel, cts.Token);
        var sessionInfo = sessionManager.GetSessions().Single(s => s.ClientLabel == clientLabel);
        sessionInfo.Transport.Should().Be("WebSocket");

        // Synthetic envelope: cursor 1 (<= replayCursor), unique eventId never
        // recorded in the per-session dedup LRU. The default subscription
        // matches layer 0 so the broadcast will queue this frame.
        var staleEventId = $"fence-stale-{Guid.NewGuid():N}";
        var staleEnvelope = new FeatureStreamEnvelope
        {
            EventId = staleEventId,
            Cursor = 1,
            Timestamp = DateTimeOffset.UtcNow,
            ServiceId = serviceId,
            LayerId = 0,
            ObjectId = 9999,
            Operation = "insert",
            Protocol = "rest",
            RequestId = $"req-fence-stale-{Guid.NewGuid():N}"
        };
        sessionManager.Broadcast(FeatureStreamMessage.Data(staleEnvelope));

        // Publish a fresh probe event after the stale broadcast; receiving the probe
        // proves the writer processed past the queued stale envelope without emitting it.
        var probe = await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = serviceId,
            LayerId = 0,
            ObjectId = 2,
            Operation = "insert",
            Protocol = "rest",
            RequestId = $"req-fence-probe-{Guid.NewGuid():N}"
        });

        var sawStale = await WaitForWebSocketCursorAsync(
            ws,
            new WebSocketCursorWait(probe.Cursor, serviceId, staleEventId),
            cts.Token);
        sawStale.Should().BeFalse(
            "the default-subscription cursor fence must drop queued frames whose cursor is at or below replayCursor");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    private sealed record WebSocketCursorWait(long TargetCursor, string ServiceId, string? UnexpectedEventId = null);

    private static async Task<bool> WaitForWebSocketCursorAsync(
        WebSocket webSocket,
        WebSocketCursorWait wait,
        CancellationToken cancellationToken)
    {
        var sawUnexpected = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = await ReceiveWebSocketJsonAsync(webSocket, cancellationToken);
            if (frame.GetProperty("type").GetString() != "feature-change")
            {
                continue;
            }

            if (wait.UnexpectedEventId is not null &&
                frame.TryGetProperty("eventId", out var eventIdProp) &&
                eventIdProp.GetString() == wait.UnexpectedEventId)
            {
                sawUnexpected = true;
            }

            if (frame.TryGetProperty("cursor", out var cursorProp) &&
                cursorProp.GetInt64() == wait.TargetCursor &&
                frame.TryGetProperty("serviceId", out var svc) &&
                svc.GetString() == wait.ServiceId)
            {
                return sawUnexpected;
            }
        }
    }

    // Durable cross-node polling snapshots active control subscriptions and replays
    // from each subscription watermark through generation and deduplication claims.
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_ControlSubscription_RecoversCrossNodeEventViaDurablePoll()
    {
        var logger = Substitute.For<ILogger<FeatureStreamEndpointsLog>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var fixture = new WebAppFixture()
            .ReplaceService<ILogger<FeatureStreamEndpointsLog>>(logger)
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        // Tight poll interval so the test does not have to wait the default.
                        ["FeatureStreaming:CrossNodeSyncInterval"] = "00:00:00.100"
                    });
                });
            })
            .WithoutRealtimeRelay();

        await fixture.InitializeAsync();
        try
        {
            var wsClient = fixture.CreateWebSocketClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            using var ws = await wsClient.ConnectAsync(
                new Uri("ws://localhost/api/v1/streaming/features?clientLabel=control-poll-recovery"),
                cts.Token);

            // Drain the connect status frame.
            _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

            // Subscribe via control frame to a specific layer with no replay cursor.
            // The pre-add cursor capture seeds the per-subscription poll watermark
            // so the next poll surfaces events committed strictly after this point.
            await SendWebSocketJsonAsync(
                ws,
                """{"type":"subscribe","subscriptionId":"control-poll","layerId":0}""",
                cts.Token);
            var subscribed = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            subscribed.GetProperty("status").GetString().Should().Be("subscribed");
            subscribed.GetProperty("subscriptionId").GetString().Should().Be("control-poll");

            // With the relay removed, this change reaches the session only through
            // the durable-store poll, as a change this node's relay missed would.
            const string crossNodeServiceId = "test";
            await fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = crossNodeServiceId,
                LayerId = 0,
                ObjectId = 4242,
                Operation = "insert",
                Protocol = "rest",
                RequestId = "req-cross-node-poll"
            }, cts.Token);

            // Wait for the control subscription: a cross-node store sweep delivers one frame
            // per matching subscription.
            var sawControlSubFrame = false;
            while (!sawControlSubFrame)
            {
                cts.Token.ThrowIfCancellationRequested();
                var frame = await ReceiveWebSocketJsonAsync(ws, cts.Token);
                if (frame.GetProperty("type").GetString() != "feature-change")
                {
                    continue;
                }

                if (frame.TryGetProperty("serviceId", out var svc) && svc.GetString() == crossNodeServiceId
                    && frame.GetProperty("subscriptionId").GetString() == "control-poll")
                {
                    sawControlSubFrame = true;
                }
            }

            sawControlSubFrame.Should().BeTrue(
                "the writer's cross-node poll must replay durable-store events to control-frame subscriptions");

            var replayRecords = logger.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
                .Select(call => call.GetArguments())
                .Where(arguments => arguments[1] is EventId { Id: 5005 })
                .ToArray();
            Assert.NotEmpty(replayRecords);
            Assert.All(replayRecords, arguments => Assert.Equal(LogLevel.Debug, arguments[0]));

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_LiveSendsToControlSubscription_AdvanceDurablePollWatermark()
    {
        await StartDefaultApplicationAsync();
        var wsClient = _fixture.CreateWebSocketClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var ws = await wsClient.ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?clientLabel=watermark-advance"),
            cts.Token);

        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        await SendWebSocketJsonAsync(
            ws,
            """{"type":"subscribe","subscriptionId":"sub-watermark","layerId":0}""",
            cts.Token);
        var subscribed = await ReceiveWebSocketJsonAsync(ws, cts.Token);
        subscribed.GetProperty("status").GetString().Should().Be("subscribed");

        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        await WaitForSessionAsync(sessionManager, "watermark-advance", cts.Token);
        var sessionId = sessionManager.GetSessions()
            .Single(s => s.ClientLabel == "watermark-advance").SessionId;

        const string serviceId = "test";
        const int eventCount = 4;
        for (var i = 0; i < eventCount; i++)
        {
            await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = serviceId,
                LayerId = 0,
                ObjectId = i,
                Operation = "insert",
                Protocol = "rest",
                RequestId = $"req-watermark-{i}"
            });
        }

        // Drain frames until all eventCount events have been delivered to
        // the control subscription and capture the highest cursor seen.
        var deliveredCursors = new List<long>();
        while (deliveredCursors.Count < eventCount)
        {
            cts.Token.ThrowIfCancellationRequested();
            var frame = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            if (frame.GetProperty("type").GetString() != "feature-change")
            {
                continue;
            }

            if (frame.GetProperty("subscriptionId").GetString() != "sub-watermark"
                || frame.GetProperty("serviceId").GetString() != serviceId)
            {
                continue;
            }

            deliveredCursors.Add(frame.GetProperty("cursor").GetInt64());
        }

        var maxDelivered = deliveredCursors.Max();

        // The advance call sits inside the same loop iteration as the send
        // and runs synchronously after it completes. By the time the test has
        // received all four frames the writer has executed the corresponding
        // TryAdvanceSubscriptionPollCursor calls; a small bounded poll
        // tolerates async scheduling slack.
        long observedCursor = 0;
        for (var i = 0; i < 50 && !cts.Token.IsCancellationRequested; i++)
        {
            var snapshot = sessionManager.GetActivePollableSubscriptions(sessionId);
            var sub = snapshot.FirstOrDefault(s => s.SubscriptionId == "sub-watermark");
            if (sub.SubscriptionId is not null && sub.LastPolledCursor >= maxDelivered)
            {
                observedCursor = sub.LastPolledCursor;
                break;
            }

            await Task.Delay(20, cts.Token);
        }

        observedCursor.Should().BeGreaterThanOrEqualTo(
            maxDelivered,
            "live sends to a control-frame subscription must advance the per-subscription poll watermark to prevent the next durable sweep from re-emitting events whose dedup keys evicted from the bounded RecentEventIdCapacity LRU");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    // Durable polling must keep its deadline under continuous outbound traffic, with
    // bounded slack from the ongoing drain. Keep the channel hot using heartbeat
    // broadcasts, which bypass cursor fences without advancing watermarks. The
    // store-only event therefore remains above the subscription poll watermark.
    // Ordinary live publisher sends would advance it beyond the recovery target.
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_DurablePoll_FiresUnderContinuousOutboundTraffic()
    {
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        // Tight interval so the test does not pay the default cadence
                        // and can verify recovery within a bounded budget.
                        ["FeatureStreaming:CrossNodeSyncInterval"] = "00:00:00.150"
                    });
                });
            })
            .WithoutRealtimeRelay();

        await fixture.InitializeAsync();
        try
        {
            var sessionManager = fixture.GetService<FeatureStreamSessionManager>();
            var wsClient = fixture.CreateWebSocketClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            using var ws = await wsClient.ConnectAsync(
                new Uri("ws://localhost/api/v1/streaming/features?clientLabel=poll-starvation"),
                cts.Token);

            _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

            await SendWebSocketJsonAsync(
                ws,
                """{"type":"subscribe","subscriptionId":"sub-poll-starvation","layerId":0}""",
                cts.Token);
            var subscribed = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            subscribed.GetProperty("status").GetString().Should().Be("subscribed");

            using var stopHeartbeats = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var heartbeatTask = Task.Run(async () =>
            {
                while (!stopHeartbeats.IsCancellationRequested)
                {
                    try
                    {
                        sessionManager.BroadcastHeartbeat();
                        await Task.Delay(20, stopHeartbeats.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            });

            // Let the heartbeat loop populate the channel before injecting
            // the cross-node event so the writer is exercising the
            // hot-channel WhenAny path when the deadline elapses.
            await Task.Delay(TimeSpan.FromMilliseconds(200), cts.Token);

            const string crossNodeServiceId = "test";
            await fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = crossNodeServiceId,
                LayerId = 0,
                ObjectId = 0xCAFE,
                Operation = "insert",
                Protocol = "rest",
                RequestId = "req-cross-node-starvation"
            }, cts.Token);

            var sawCrossNodeFrame = false;
            using var observeCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            observeCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                while (!sawCrossNodeFrame)
                {
                    var frame = await ReceiveWebSocketJsonAsync(ws, observeCts.Token);
                    if (frame.GetProperty("type").GetString() != "feature-change")
                    {
                        continue;
                    }

                    if (frame.TryGetProperty("serviceId", out var svc)
                        && svc.GetString() == crossNodeServiceId
                        && frame.GetProperty("subscriptionId").GetString() == "sub-poll-starvation")
                    {
                        sawCrossNodeFrame = true;
                    }
                }
            }
            finally
            {
                stopHeartbeats.Cancel();
                try
                {
                    await heartbeatTask.ConfigureAwait(false);
                }
                catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
                {
                    // Intentional: heartbeat loop errors during teardown are not relevant to the
                    // test outcome above, and the loop can fail with any exception type once
                    // cancellation races the WebSocket close.
                }
            }

            sawCrossNodeFrame.Should().BeTrue(
                "the durable-store sweep must fire on schedule even under continuous outbound traffic so cross-node events are not starved by the WhenAny race");

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithoutUpgradeOrSseHeader_Returns400()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync("/api/v1/streaming/features");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithoutAuth_ReturnsUnauthorized()
    {
        var fixture = await _host.GetVariantAsync("dev-auth-off", CreateDevAuthOffFixture);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features?cursor=features:1");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_CommunityEdition_ReturnsPaymentRequired()
    {
        var fixture = await _host.GetVariantAsync("community", CreateCommunityFixture);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features?layers=0");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.CreateAdminClient().SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithLegacyLayerIdsParam_AndUnknownLayer_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?layerIds=99999");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("Layer 99999 not found");
    }

    // Companion check: `?layers=...` must produce the same unknown-layer
    // outcome as `?layerIds=...`, confirming the unified helper.
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithLayersParam_AndUnknownLayer_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?layers=99999");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("Layer 99999 not found");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithEmptyLayersParam_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?layers=,");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("at least one layer ID");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithEmptyLegacyLayerIdsParam_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?layerIds=,%20,");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("at least one layer ID");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithoutAuthAndEmptyLayersParam_DoesNotBypassUnfilteredGate()
    {
        var fixture = await _host.GetVariantAsync("dev-auth-off", CreateDevAuthOffFixture);

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "/api/v1/streaming/features?layers=,");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            // Either 400 (parser rejection runs first) or 401 (auth gate
            // runs first). Both are correct; the critical assertion is
            // that we are NOT 200 with an open SSE stream.
            response.StatusCode.Should().NotBe(HttpStatusCode.OK);
            response.Content.Headers.ContentType?.MediaType.Should().NotBe("text/event-stream");
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithUnsupportedFunctionFilter_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        var encodedFilter = Uri.EscapeDataString("UPPER(name) = 'ALICE'");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/streaming/features?layers=0&filter={encodedFilter}");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("function calls");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithUnsupportedFilterLanguage_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        var encodedFilter = Uri.EscapeDataString("name = 'alpha'");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/streaming/features?layers=0&filter={encodedFilter}&filter-lang=unsupported");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("Unsupported filter language");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithBboxWithoutSingleLayer_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?bbox=-122.5,37.5,-122.0,38.0");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("exactly one layer");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithProjectedBboxLayer_AllowsSseHandshake()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/streaming/features?layers={SpatialReferenceTestLayerCatalog.PointLayerId}&bbox=-122.5,37.5,-122.0,38.0");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithUnsupportedPolygonFilter_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?layers=0&intersects=1");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("polygonIntersects");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithTemporalFilterOnNonTimeAwareLayer_ReturnsBadRequest()
    {
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IMetadataV2GraphProvider>(BuildStreamMetadataProvider(timeAware: false));

        await fixture.InitializeAsync();

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "/api/v1/streaming/features?layers=0&datetime=2023-01-01T00:00:00Z/2023-02-01T00:00:00Z");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.CreateAdminClient().SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("not time-aware");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithTemporalFilterOnTimeAwareLayer_AllowsSseHandshake()
    {
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IMetadataV2GraphProvider>(BuildStreamMetadataProvider(timeAware: true));

        await fixture.InitializeAsync();

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "/api/v1/streaming/features?layers=0&datetime=2023-01-01T00:00:00Z/2023-02-01T00:00:00Z");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await fixture.CreateAdminClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var body = response.StatusCode == HttpStatusCode.OK
                ? string.Empty
                : await response.Content.ReadAsStringAsync(cts.Token);

            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // ─── AC: Client can open an SSE connection ──────────────────────────

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_Connect_ReturnsEventStreamWithProxyBufferingDisabled()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        // ResponseHeadersRead completes as soon as headers arrive; the 5-second
        // timeout should only fire if the SSE handshake never completes.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.CacheControl.NoTransform.Should().BeTrue();
        response.Headers.GetValues("X-Accel-Buffering").Should().ContainSingle().Which.Should().Be("no");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_Connect_ReceivesStatusEvent()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features?layers=0");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var status = await ReadNextSseEventAsync(reader, cts.Token);

        status.EventName.Should().Be("status");
        status.Data.GetProperty("type").GetString().Should().Be("status");
        status.Data.GetProperty("status").GetString().Should().Be("connected");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_ReplayEnvelope_IncludesFullSdkContractFields()
    {
        await StartDefaultApplicationAsync();
        const string serviceId = "test";

        var stored = await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            SourceId = "postgres-cdc",
            ServiceId = serviceId,
            LayerId = 0,
            ObjectId = 4321,
            Operation = "create",
            Protocol = "rest",
            RequestId = "req-shape",
            GeometryJson = """{"type":"Point","coordinates":[-157.8583,21.3069]}""",
            GeometrySrid = 4326,
            GeometryEnvelope = [-157.8583d, 21.3069d, -157.8583d, 21.3069d],
            PropertiesJson = """{"name":"Honolulu","status":"active"}"""
        });

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/streaming/features?layers=0&cursor={FeatureStreamCursor.Format(stored.Cursor - 1)}");
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        JsonElement envelope = default;
        while (!cts.Token.IsCancellationRequested)
        {
            var evt = await ReadNextSseEventAsync(reader, cts.Token);
            if (evt.EventName != "feature-change" ||
                evt.Data.GetProperty("serviceId").GetString() != serviceId)
            {
                continue;
            }

            envelope = evt.Data.Clone();
            break;
        }

        envelope.ValueKind.Should().Be(JsonValueKind.Object);
        envelope.GetProperty("type").GetString().Should().Be("feature-change");
        envelope.GetProperty("sourceId").GetString().Should().Be("postgres-cdc");
        envelope.GetProperty("serviceId").GetString().Should().Be(serviceId);
        envelope.GetProperty("layerId").GetInt32().Should().Be(0);
        envelope.GetProperty("featureId").GetString().Should().Be("4321");
        envelope.GetProperty("objectId").GetInt64().Should().Be(4321);
        envelope.GetProperty("operation").GetString().Should().Be("insert");
        envelope.GetProperty("cursor").GetInt64().Should().Be(stored.Cursor);
        envelope.GetProperty("timestamp").GetDateTimeOffset().Should().BeCloseTo(stored.Timestamp, TimeSpan.FromSeconds(1));
        envelope.GetProperty("geometry").GetProperty("type").GetString().Should().Be("Point");
        envelope.GetProperty("geometryCrs").GetString().Should().Be("EPSG:4326");
        envelope.GetProperty("attributes").GetProperty("name").GetString().Should().Be("Honolulu");
        envelope.GetProperty("subscriptionId").GetString().Should().Be("default");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task Capabilities_ProEdition_AdvertisesTransportsFiltersAndLayers()
    {
        await StartDefaultApplicationAsync();
        using var response = await _client.GetAsync("/api/v1/streaming/features/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("enabled").GetBoolean().Should().BeTrue();
        data.GetProperty("minimumEdition").GetString().Should().Be("Pro");
        data.GetProperty("transports").EnumerateArray().Select(item => item.GetString())
            .Should().Contain(["websocket", "sse"]);
        data.GetProperty("filterFamilies").EnumerateArray().Select(item => item.GetString())
            .Should().Contain(["layer", "bbox", "attribute", "temporal"]);
        data.GetProperty("replaySupported").GetBoolean().Should().BeTrue();
        data.GetProperty("layers").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task Capabilities_CommunityEdition_DisablesStreamingMetadata()
    {
        var fixture = await _host.GetVariantAsync("community", CreateCommunityFixture);

        try
        {
            using var response = await fixture.CreateAdminClient().GetAsync("/api/v1/streaming/features/capabilities");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var data = doc.RootElement.GetProperty("data");
            data.GetProperty("enabled").GetBoolean().Should().BeFalse();
            data.GetProperty("edition").GetString().Should().Be("Community");
            data.GetProperty("transports").GetArrayLength().Should().Be(0);
            data.GetProperty("filterFamilies").GetArrayLength().Should().Be(0);
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task Capabilities_OmitsLayersWhoseServicePolicyDenies()
    {
        var fixture = await _host.GetVariantAsync("service-level-access", CreateServiceLevelAccessFixture);

        try
        {
            using var response = await fixture.CreateClient().GetAsync("/api/v1/streaming/features/capabilities");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            StreamLayerIds(body).Should().Equal(ServiceLevelAccessStreamLayerCatalog.OpenLayerId);
            body.Should().NotContain("Layer In Restricted Service");

            using var adminResponse = await fixture.CreateAdminClient().GetAsync("/api/v1/streaming/features/capabilities");
            StreamLayerIds(await adminResponse.Content.ReadAsStringAsync()).Should().Contain(
                ServiceLevelAccessStreamLayerCatalog.RestrictedServiceLayerId,
                "a full administrator passes every service role list");
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithServiceIdAndForeignLayer_ReturnsBadRequest()
    {
        var fixture = await _host.GetVariantAsync("service-level-access", CreateServiceLevelAccessFixture);

        try
        {
            // Layer 9 is in restricted-svc; specifying serviceId=open-svc must reject.
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"/api/v1/streaming/features?serviceId=open-svc&layers={ServiceLevelAccessStreamLayerCatalog.RestrictedServiceLayerId}");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.CreateAdminClient().SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            // Apostrophe is escaped as ' in JSON so match the unambiguous prefix.
            body.Should().Contain($"Layer {ServiceLevelAccessStreamLayerCatalog.RestrictedServiceLayerId} is not part of service");
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithServiceIdOnly_ScopesSessionToRoutableStorageLayers()
    {
        var fixture = await _host.GetVariantAsync("service-only-filter", CreateServiceOnlyFilterFixture);

        try
        {
            var sessionManager = fixture.GetService<FeatureStreamSessionManager>();
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"/api/v1/streaming/features?serviceId={ServiceOnlyFilterStreamLayerCatalog.ServiceName}&clientLabel=service-only-scope");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await fixture.CreateAdminClient().SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            await WaitForSessionAsync(sessionManager, "service-only-scope", cts.Token);

            var session = sessionManager.GetSessions()
                .Single(candidate => candidate.ClientLabel == "service-only-scope");
            session.ServiceIdFilter.Should().Be(ServiceOnlyFilterStreamLayerCatalog.ServiceName);
            session.LayerIdFilter.Should().Equal(ServiceOnlyFilterStreamLayerCatalog.RoutableStorageLayerId);
            session.LayerIdFilter.Should().NotContain(ServiceOnlyFilterStreamLayerCatalog.RetiredStorageLayerId);
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithServiceIdOnlyAndNoRoutableLayers_ReturnsBadRequest()
    {
        var fixture = await _host.GetVariantAsync("service-only-filter", CreateServiceOnlyFilterFixture);

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"/api/v1/streaming/features?serviceId={ServiceOnlyFilterStreamLayerCatalog.EmptyServiceName}");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.CreateAdminClient().SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            body.Should().Contain("has no routable layers");
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_UnfilteredSubscription_ExcludesRetiredRoutes()
    {
        var fixture = await _host.GetVariantAsync("service-only-filter", CreateServiceOnlyFilterFixture);

        try
        {
            var wsClient = fixture.CreateWebSocketClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var ws = await wsClient.ConnectAsync(
                new Uri("ws://localhost/api/v1/streaming/features?clientLabel=unfiltered-routability"),
                cts.Token);
            _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);
            await WaitForSessionAsync(
                fixture.GetService<FeatureStreamSessionManager>(),
                "unfiltered-routability",
                cts.Token);
            await SendWebSocketJsonAsync(ws, """{"type":"subscribe","subscriptionId":"every-layer"}""", cts.Token);
            (await ReceiveWebSocketJsonAsync(ws, cts.Token)).GetProperty("status").GetString().Should().Be("subscribed");

            await fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = ServiceOnlyFilterStreamLayerCatalog.ServiceName,
                LayerId = ServiceOnlyFilterStreamLayerCatalog.RetiredStorageLayerId,
                ObjectId = 1,
                Operation = "insert",
                Protocol = "rest",
                RequestId = "req-unfiltered-retired",
            });
            await fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = ServiceOnlyFilterStreamLayerCatalog.ServiceName,
                LayerId = ServiceOnlyFilterStreamLayerCatalog.RoutableStorageLayerId,
                ObjectId = 2,
                Operation = "insert",
                Protocol = "rest",
                RequestId = "req-unfiltered-active",
            });

            while (true)
            {
                var frame = await ReceiveWebSocketJsonAsync(ws, cts.Token);
                if (!IsFeatureChangeFrame(frame))
                {
                    continue;
                }

                frame.GetProperty("layerId").GetInt32()
                    .Should().NotBe(ServiceOnlyFilterStreamLayerCatalog.RetiredStorageLayerId);
                if (frame.GetProperty("layerId").GetInt32() == ServiceOnlyFilterStreamLayerCatalog.RoutableStorageLayerId)
                {
                    break;
                }
            }

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
        }
        finally
        {
            FeatureStreamProHost.DropSessions(fixture);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task Capabilities_OmitsLayersTheCallerCannotAccess()
    {
        var fixture = new WebAppFixture()
            .WithTestAuthorization()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IMetadataV2GraphProvider>(MixedAccessStreamLayerCatalog.BuildMetadataProvider());

        await fixture.InitializeAsync();

        try
        {
            // An anonymous caller lacks role "restricted-stream-reader", so the
            // capabilities response must filter the restricted layer out entirely.
            using var response = await fixture.CreateClient().GetAsync("/api/v1/streaming/features/capabilities");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var data = doc.RootElement.GetProperty("data");
            var layers = data.GetProperty("layers").EnumerateArray().ToList();

            layers.Should().HaveCount(1);
            layers[0].GetProperty("layerId").GetInt32().Should().Be(MixedAccessStreamLayerCatalog.VisibleLayerId);
            layers[0].GetProperty("name").GetString().Should().Be("Public Stream Layer");

            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("Restricted Stream Layer");

            using var adminResponse = await fixture.CreateAdminClient().GetAsync("/api/v1/streaming/features/capabilities");
            StreamLayerIds(await adminResponse.Content.ReadAsStringAsync()).Should().Contain(
                MixedAccessStreamLayerCatalog.RestrictedLayerId, "a full administrator passes every layer role list");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData("/api/v1/streaming/features?layerIds=0&filter=name%20%3D%20'a'")]
    [InlineData("/api/v1/streaming/features?layerIds=0&datetime=2023-01-01T00:00:00Z/2023-02-01T00:00:00Z")]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_WithRefusedCallerVisibleLayer_OnFilterOrDatetime_ReturnsForbidden(string path)
    {
        var fixture = new WebAppFixture()
            .WithTestAuthorization()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IMetadataV2GraphProvider>(MixedAccessStreamLayerCatalog.BuildMetadataProvider())
            .ReplaceService<IFieldMaskSource>(new RefusingFieldMaskSource());

        await fixture.InitializeAsync();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.CreateClient().SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private sealed class RefusingFieldMaskSource : IFieldMaskSource
    {
        public Task<ImmutableArray<string>> ResolveAsync(
            MetadataV2Object resource,
            CancellationToken cancellationToken = default)
            => Task.FromException<ImmutableArray<string>>(
                new Honua.Core.Exceptions.ResourceAccessDeniedException());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_WhenSessionLimitReached_ReturnsServiceUnavailable()
    {
        var fixture = CreateLimitedStreamingFixture(1);
        await fixture.InitializeAsync();

        try
        {
            var sessionManager = fixture.GetService<FeatureStreamSessionManager>();
            using var heldClient = fixture.CreateAdminClient();
            using var heldRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features");
            heldRequest.Headers.Accept.ParseAdd("text/event-stream");
            using var heldSession = await heldClient.SendAsync(heldRequest, HttpCompletionOption.ResponseHeadersRead);
            heldSession.StatusCode.Should().Be(HttpStatusCode.OK);

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var response = await fixture.CreateAdminClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("session limit");
            sessionManager.SessionCount.Should().Be(1);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_WhenSessionLimitReached_ReturnsServiceUnavailable()
    {
        var fixture = CreateLimitedStreamingFixture(1);
        await fixture.InitializeAsync();

        try
        {
            var sessionManager = fixture.GetService<FeatureStreamSessionManager>();
            using var heldClient = fixture.CreateAdminClient();
            using var heldRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features");
            heldRequest.Headers.Accept.ParseAdd("text/event-stream");
            using var heldSession = await heldClient.SendAsync(heldRequest, HttpCompletionOption.ResponseHeadersRead);
            heldSession.StatusCode.Should().Be(HttpStatusCode.OK);

            var wsClient = fixture.CreateWebSocketClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                wsClient.ConnectAsync(new Uri("ws://localhost/api/v1/streaming/features?clientLabel=ws-limit"), cts.Token));

            ex.Message.Should().Contain("503");
            sessionManager.SessionCount.Should().Be(1);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_FreshConnect_DeliversFirstLiveEvent()
    {
        await StartDefaultApplicationAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var connected = await ReadNextSseEventAsync(reader, cts.Token);
        connected.EventName.Should().Be("status");
        connected.Data.GetProperty("status").GetString().Should().Be("connected");
        var published = await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ObjectId = 1,
            Operation = "create",
            Protocol = "rest",
            RequestId = $"req-{Guid.NewGuid().ToString("N")[..8]}"
        }, cts.Token);
        var receivedCursor = await ReadUntilPublishedEventAsync(reader, published, cts.Token);
        receivedCursor.Should().Be(published.Cursor, "the first live event should be delivered on a fresh connection");
    }

    private static async Task<long> ReadUntilPublishedEventAsync(
        StreamReader reader,
        FeatureChangeEvent published,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var sseEvent = await ReadNextSseEventAsync(reader, cancellationToken);
            if (sseEvent.EventName != "feature-change")
            {
                continue;
            }

            var eventId = sseEvent.Data.GetProperty("eventId").GetString();
            var cursor = sseEvent.Data.GetProperty("cursor").GetInt64();
            if (eventId == published.EventId && cursor == published.Cursor)
            {
                return cursor;
            }
        }
    }

    // ─── AC: Server sends heartbeat frames ──────────────────────────────

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Heartbeat_BroadcastsToConnectedSessions()
    {
        await StartDefaultApplicationAsync();
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        using var session = sessionManager.CreateSession("WebSocket", "hb-test");

        sessionManager.BroadcastHeartbeat();

        session.Reader.TryRead(out var msg).Should().BeTrue();
        msg.IsHeartbeat.Should().BeTrue();
        sessionManager.HeartbeatsSent.Should().BeGreaterOrEqualTo(1);
    }

    // ─── AC: Slow consumers are disconnected after buffer limit ─────────

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task SlowConsumer_BufferOverflow_DisconnectsSession()
    {
        await StartDefaultApplicationAsync();
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        using var session = sessionManager.CreateSession("WebSocket", "slow-test");
        sessionManager.MarkDrainStarted(session.SessionId);

        // MaxBufferPerConnection defaults to 256. Fill the buffer then overflow it.
        // With drain active, TryWrite failure triggers slow-consumer disconnect.
        for (var i = 0; i < 300; i++)
        {
            sessionManager.Broadcast(FeatureStreamMessage.Data(CreateEnvelope(cursor: i)));
        }

        // Session should be disconnected as a slow consumer.
        sessionManager.GetSessions().Should().NotContain(s => s.ClientLabel == "slow-test");
        session.DisconnectToken.IsCancellationRequested.Should().BeTrue();
        sessionManager.SlowConsumerDrops.Should().BeGreaterOrEqualTo(1);
    }

    // ─── AC: Reconnect with cursor replays missed events ────────────────

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Reconnect_WithCursor_ReplaysMissedEvents()
    {
        await StartDefaultApplicationAsync();
        var uniqueId = Guid.NewGuid().ToString("N")[..8];
        const string serviceId = "test";
        var ownEvents = new List<FeatureChangeEvent>();

        // Publish 5 events on the fixture's active metadata route.
        for (var i = 0; i < 5; i++)
        {
            ownEvents.Add(await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = serviceId,
                LayerId = 0,
                ObjectId = i,
                Operation = "create",
                Protocol = "rest",
                RequestId = $"req-{uniqueId}-{i}"
            }));
        }


        // Replay from the 2nd event's cursor — should return events 3, 4, 5.
        var replayCursor = ownEvents[1].Cursor;
        var expectedCursors = ownEvents.Skip(2).Select(e => e.Cursor).ToList();

        // Open an actual SSE connection with the cursor to exercise the real replay path.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/streaming/features?cursor={FeatureStreamCursor.Format(replayCursor)}");
        request.Headers.Accept.Add(
            new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");

        // Read SSE frames from the response stream until we have collected
        // enough replayed events or the timeout fires.
        var replayedCursors = new List<long>();
        using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is null)
                {
                    break;
                }

                // SSE data lines carry the JSON envelope.
                if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    var json = line["data: ".Length..];
                    using var doc = JsonDocument.Parse(json);
                    if (!IsFeatureChangeFrame(doc.RootElement))
                    {
                        continue;
                    }

                    var cur = doc.RootElement.GetProperty("cursor").GetInt64();

                    // Only count events from this test's service.
                    var sid = doc.RootElement.GetProperty("serviceId").GetString();
                    if (sid == serviceId)
                    {
                        replayedCursors.Add(cur);
                    }

                    if (replayedCursors.Count >= expectedCursors.Count)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout — assert what we collected so far.
        }

        replayedCursors.Should().Equal(expectedCursors,
            "SSE replay should deliver exactly the events after the provided cursor");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Reconnect_WithLiveEventsPublishedDuringReplay_DeliversAll()
    {
        await StartDefaultApplicationAsync();
        var uniqueId = Guid.NewGuid().ToString("N")[..8];
        const string serviceId = "test";
        var ownEvents = new List<FeatureChangeEvent>();

        // Publish 5 initial events.
        for (var i = 0; i < 5; i++)
        {
            ownEvents.Add(await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = serviceId,
                LayerId = 0,
                ObjectId = i,
                Operation = "create",
                Protocol = "rest",
                RequestId = $"req-{uniqueId}-{i}"
            }));
        }

        // Get cursor from event 2 — events 3, 4, 5 will be replayed.
        var replayCursor = ownEvents[1].Cursor;

        // Open SSE connection with cursor.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/streaming/features?cursor={FeatureStreamCursor.Format(replayCursor)}");
        request.Headers.Accept.Add(
            new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Publish 3 more live events while the stream is connected.
        for (var i = 5; i < 8; i++)
        {
            ownEvents.Add(await _fixture.AppendChangeAsync(new FeatureChangeEventRequest
            {
                ServiceId = serviceId,
                LayerId = 0,
                ObjectId = i,
                Operation = "update",
                Protocol = "rest",
                RequestId = $"req-{uniqueId}-{i}"
            }));
        }

        // Expected: events 3-8 (skip 1, 2).
        var expectedCursors = ownEvents.Skip(2).Select(e => e.Cursor).ToList();

        // Read SSE stream and collect events from this test.
        var receivedCursors = new List<long>();
        using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is null)
                {
                    break;
                }

                if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    var json = line["data: ".Length..];
                    using var doc = JsonDocument.Parse(json);
                    if (!IsFeatureChangeFrame(doc.RootElement))
                    {
                        continue;
                    }

                    var cur = doc.RootElement.GetProperty("cursor").GetInt64();
                    var sid = doc.RootElement.GetProperty("serviceId").GetString();
                    if (sid == serviceId)
                    {
                        receivedCursors.Add(cur);
                    }

                    if (receivedCursors.Count >= expectedCursors.Count)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout — assert what we collected so far.
        }

        receivedCursors.Should().OnlyHaveUniqueItems("each event should be delivered exactly once");
        receivedCursors.Should().Equal(expectedCursors,
            "replay events 3-5 and live events 6-8 should all be delivered in cursor order");
    }

    // ─── AC: Connection count visible in admin/health endpoints ─────────

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/streaming/features/sessions")]
    public async Task ListSessions_WhenNone_ReturnsEmptyList()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync("/api/v1/admin/streaming/features/sessions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = root.GetProperty("data");
        data.GetProperty("activeSessions").GetInt32().Should().Be(0);
        data.GetProperty("sessions").GetArrayLength().Should().Be(0);
        data.TryGetProperty("generatedAt", out _).Should().BeTrue();
        data.TryGetProperty("slowConsumerDrops", out _).Should().BeTrue();
        data.TryGetProperty("heartbeatsSent", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/streaming/features/sessions")]
    public async Task ListSessions_AfterConnect_ReturnsSessionInfo()
    {
        await StartDefaultApplicationAsync();
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        using var session = sessionManager.CreateSession("WebSocket", "admin-vis-test");

        var response = await _client.GetAsync("/api/v1/admin/streaming/features/sessions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("activeSessions").GetInt32().Should().BeGreaterOrEqualTo(1);
        data.GetProperty("webSocketSessions").GetInt32().Should().BeGreaterOrEqualTo(1);

        var sessions = data.GetProperty("sessions");
        sessions.GetArrayLength().Should().BeGreaterOrEqualTo(1);

        var sessionData = sessions.EnumerateArray()
            .First(s => s.GetProperty("clientLabel").GetString() == "admin-vis-test");
        sessionData.GetProperty("transport").GetString().Should().Be("WebSocket");
        sessionData.GetProperty("durationSeconds").GetDouble().Should().BeGreaterOrEqualTo(0);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/streaming/features/sessions")]
    public async Task ListSessions_WithFilter_ReturnsSessionFilterInfo()
    {
        await StartDefaultApplicationAsync();
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        var filter = new StreamSubscriptionFilter(serviceId: "svc-admin-filter", layerIds: [1, 3]);
        using var session = sessionManager.CreateSession("SSE", "filtered-admin-vis-test", filter);

        var response = await _client.GetAsync("/api/v1/admin/streaming/features/sessions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var sessionData = doc.RootElement
            .GetProperty("data")
            .GetProperty("sessions")
            .EnumerateArray()
            .First(s => s.GetProperty("clientLabel").GetString() == "filtered-admin-vis-test");

        sessionData.GetProperty("hasFilter").GetBoolean().Should().BeTrue();
        sessionData.GetProperty("filterSummary").GetString().Should().Contain("serviceId=svc-admin-filter");
        sessionData.GetProperty("serviceIdFilter").GetString().Should().Be("svc-admin-filter");
        sessionData.GetProperty("layerIdFilter")
            .EnumerateArray()
            .Select(layerId => layerId.GetInt32())
            .Should()
            .BeEquivalentTo([1, 3]);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/streaming/features/sessions/{sessionId}")]
    public async Task DisconnectSession_ExistingId_ReturnsSuccess()
    {
        await StartDefaultApplicationAsync();
        var sessionManager = _fixture.GetService<FeatureStreamSessionManager>();
        var session = sessionManager.CreateSession("SSE", "disconnect-test");

        var response = await _client.DeleteAsync(
            $"/api/v1/admin/streaming/features/sessions/{session.SessionId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        // Verify disconnected.
        session.DisconnectToken.IsCancellationRequested.Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/streaming/features/sessions/{sessionId}")]
    public async Task DisconnectSession_UnknownId_Returns404()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.DeleteAsync(
            $"/api/v1/admin/streaming/features/sessions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static FeatureStreamEnvelope CreateEnvelope(long cursor) => new()
    {
        EventId = Guid.NewGuid().ToString(),
        Cursor = cursor,
        Timestamp = DateTimeOffset.UtcNow,
        ServiceId = "test-svc",
        LayerId = 0,
        ObjectId = 1,
        Operation = "create",
        Protocol = "rest",
        RequestId = "req-1"
    };

    private static bool IsFeatureChangeFrame(JsonElement element)
        => element.TryGetProperty("type", out var type) &&
           string.Equals(type.GetString(), "feature-change", StringComparison.Ordinal);

    private static async Task SendWebSocketJsonAsync(
        WebSocket webSocket,
        string json,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        await webSocket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken);
    }

    private static async Task<JsonElement> ReceiveWebSocketJsonAsync(
        WebSocket webSocket,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await webSocket.ReceiveAsync(buffer, cancellationToken);
            result.MessageType.Should().Be(WebSocketMessageType.Text);
            stream.Write(buffer, 0, result.Count);

            if (!result.EndOfMessage)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(stream.ToArray());
            return doc.RootElement.Clone();
        }
    }

    private static async Task<SseEvent> ReadNextSseEventAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        string? eventName = null;
        string? data = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                throw new EndOfStreamException("SSE stream ended before an event was received.");
            }

            if (line.Length == 0)
            {
                if (eventName is not null && data is not null)
                {
                    using var doc = JsonDocument.Parse(data);
                    return new SseEvent(eventName, doc.RootElement.Clone());
                }

                eventName = null;
                data = null;
                continue;
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line["event: ".Length..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line["data: ".Length..];
            }
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private sealed record SseEvent(string EventName, JsonElement Data);

    private static WebAppFixture CreateDevAuthOffFixture()
        => new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "test-stream-admin-key");
            });

    private static int[] StreamLayerIds(string capabilitiesBody)
    {
        using var document = JsonDocument.Parse(capabilitiesBody);
        return document.RootElement.GetProperty("data").GetProperty("layers").EnumerateArray()
            .Select(layer => layer.GetProperty("layerId").GetInt32()).ToArray();
    }

    private static WebAppFixture CreateCommunityFixture()
        => new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Community));

    // Without the development bypass, an anonymous caller is a real principal without roles.
    private static WebAppFixture CreateServiceLevelAccessFixture()
        => new WebAppFixture()
            .WithTestAuthorization()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IMetadataV2GraphProvider>(ServiceLevelAccessStreamLayerCatalog.BuildMetadataProvider());

    private static WebAppFixture CreateServiceOnlyFilterFixture()
        => new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IMetadataV2GraphProvider>(ServiceOnlyFilterStreamLayerCatalog.BuildMetadataProvider());

    private static WebAppFixture CreateLimitedStreamingFixture(int maxConcurrentSessions)
        => new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["FeatureStreaming:MaxConcurrentSessions"] = maxConcurrentSessions.ToString(CultureInfo.InvariantCulture)
                    });
                });
            });

    private static async Task WaitForSessionAsync(
        FeatureStreamSessionManager manager, string clientLabel, CancellationToken ct)
    {
        for (var i = 0; i < 50 && !ct.IsCancellationRequested; i++)
        {
            if (manager.GetSessions().Any(s => s.ClientLabel == clientLabel))
            {
                return;
            }

            await Task.Delay(20, ct);
        }
    }

    // Two services: "open-svc" is anonymous-readable and "restricted-svc" has a role-gated access
    // policy while its layer has no layer-level policy. An anonymous caller lacks the role; a full
    // administrator passes every service role list. Used to verify that streaming surfaces evaluate
    // service-level policies, not just layer-level ones.
    private static class ServiceLevelAccessStreamLayerCatalog
    {
        public const int OpenLayerId = 0;
        public const int RestrictedServiceLayerId = 9;


        public static TestMetadataV2GraphProvider BuildMetadataProvider()
            => new TestMetadataV2GraphBuilder()
                .AddResource("res-stream-open", "Public Stream Layer", MetadataV2ObjectType.FeatureDataset)
                .AddStorageBinding("binding-stream-open", "res-stream-open", "test.layers.open", storageLayerId: OpenLayerId)
                .AddResource("res-stream-restricted-service", "Layer In Restricted Service", MetadataV2ObjectType.FeatureDataset)
                .AddStorageBinding("binding-stream-restricted-service", "res-stream-restricted-service", "test.layers.restricted", storageLayerId: RestrictedServiceLayerId)
                .AddService(
                    "svc-open-stream",
                    "open-svc",
                    protocols: MetadataV2ServiceProtocols.All,
                    accessPolicy: new AccessPolicy { AllowAnonymous = true })
                .AddService(
                    "svc-restricted-stream",
                    "restricted-svc",
                    protocols: MetadataV2ServiceProtocols.All,
                    accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-stream-reader"] })
                .AddPublication("pub-stream-open", "svc-open-stream", "res-stream-open", layerIndex: OpenLayerId, storageBindingId: "binding-stream-open")
                .AddPublication(
                    "pub-stream-restricted-service",
                    "svc-restricted-stream",
                    "res-stream-restricted-service",
                    layerIndex: RestrictedServiceLayerId,
                    storageBindingId: "binding-stream-restricted-service")
                .BuildProvider();

    }

    // Mixes one anonymous-readable layer with one role-restricted layer. The
    // capabilities endpoint must filter the restricted layer out for callers
    // that lack the role, so its name/CRS/time-aware status is not leaked.
    private static class MixedAccessStreamLayerCatalog
    {
        public const int VisibleLayerId = 0;
        public const int RestrictedLayerId = 7;


        public static TestMetadataV2GraphProvider BuildMetadataProvider()
            => new TestMetadataV2GraphBuilder()
                .AddResource(
                    "res-stream-visible",
                    "Public Stream Layer",
                    MetadataV2ObjectType.FeatureDataset,
                    accessPolicy: new AccessPolicy { AllowAnonymous = true })
                .AddStorageBinding("binding-stream-visible", "res-stream-visible", "test.layers.visible", storageLayerId: VisibleLayerId)
                .AddResource(
                    "res-stream-restricted",
                    "Restricted Stream Layer",
                    MetadataV2ObjectType.FeatureDataset,
                    accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-stream-reader"] })
                .AddStorageBinding("binding-stream-restricted", "res-stream-restricted", "test.layers.restricted", storageLayerId: RestrictedLayerId)
                .AddService("svc-stream-test", "stream-test", protocols: MetadataV2ServiceProtocols.All)
                .AddPublication("pub-stream-visible", "svc-stream-test", "res-stream-visible", layerIndex: VisibleLayerId, storageBindingId: "binding-stream-visible")
                .AddPublication("pub-stream-restricted", "svc-stream-test", "res-stream-restricted", layerIndex: RestrictedLayerId, storageBindingId: "binding-stream-restricted")
                .BuildProvider();

    }

    private static class ServiceOnlyFilterStreamLayerCatalog
    {
        public const string ServiceName = "service-only-filter";
        public const string EmptyServiceName = "empty-service-only-filter";
        public const int RoutableStorageLayerId = 41;
        public const int RetiredStorageLayerId = 42;

        public static TestMetadataV2GraphProvider BuildMetadataProvider()
        {
            var graph = new TestMetadataV2GraphBuilder()
                .AddResource("res-service-only-active", "Active Layer", MetadataV2ObjectType.FeatureDataset)
                .AddStorageBinding(
                    "binding-service-only-active",
                    "res-service-only-active",
                    "test.layers.service_only_active",
                    storageLayerId: RoutableStorageLayerId)
                .AddResource("res-service-only-retired", "Retired Layer", MetadataV2ObjectType.FeatureDataset)
                .AddStorageBinding(
                    "binding-service-only-retired",
                    "res-service-only-retired",
                    "test.layers.service_only_retired",
                    storageLayerId: RetiredStorageLayerId)
                .AddService("svc-service-only-filter", ServiceName, protocols: MetadataV2ServiceProtocols.All)
                .AddService("svc-empty-service-only-filter", EmptyServiceName, protocols: MetadataV2ServiceProtocols.All)
                .AddPublication(
                    "pub-service-only-active",
                    "svc-service-only-filter",
                    "res-service-only-active",
                    layerIndex: 1,
                    storageBindingId: "binding-service-only-active")
                .AddPublication(
                    "pub-service-only-retired",
                    "svc-service-only-filter",
                    "res-service-only-retired",
                    layerIndex: 2,
                    storageBindingId: "binding-service-only-retired")
                .Build();

            graph = graph with
            {
                Publications = graph.Publications
                    .Select(publication => publication.Metadata.Id == "pub-service-only-retired"
                        ? publication with
                        {
                            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired }
                        }
                        : publication)
                    .ToArray()
            };

            return new TestMetadataV2GraphProvider(graph);
        }
    }

    private static TestMetadataV2GraphProvider BuildStreamMetadataProvider(bool timeAware)
    {
        var temporal = timeAware
            ? new MetadataV2ObjectTemporal { StartTimeField = "timestamp" }
            : null;

        return new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-layer-0",
                "Time Aware Stream Layer",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                    new MetadataV2Field { Name = "timestamp", Type = MetadataV2FieldType.DateTime },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry },
                ],
                temporal: temporal)
            .AddStorageBinding(
                "binding-layer-0",
                "res-layer-0",
                "test.layers.0",
                storageLayerId: 0)
            .AddService("svc-test", "test", protocols: MetadataV2ServiceProtocols.All)
            .AddPublication(
                "pub-layer-0",
                "svc-test",
                "res-layer-0",
                layerIndex: 0,
                storageBindingId: "binding-layer-0")
            .BuildProvider();
    }
}
