// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class AlertStreamAccessTests
{
    private const string FeatureName = "row-value";
    private const string FeatureGeometry = "0101000000";

    [UnitTest]
    [Endpoint("GET /api/v1/admin/operations/streaming/alerts")]
    public async Task Alerts_FullAdministrator_ReceivesTheFeatureSnapshot()
    {
        var alert = await ReceiveAlertAsync("admin:*");

        alert.GetRawText().Should().Contain("Speeding").And.Contain(FeatureName).And.Contain(FeatureGeometry);
    }

    [UnitTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [Endpoint("GET /api/v1/admin/operations/streaming/alerts")]
    public async Task Alerts_NarrowerAdminGrant_ReceivesTheAlertWithoutTheFeatureSnapshot(string permission)
    {
        var alert = await ReceiveAlertAsync(permission);

        alert.GetProperty("ruleId").GetInt64().Should().Be(7);
        alert.GetRawText().Should().Contain("Speeding").And.NotContain(FeatureName).And.NotContain(FeatureGeometry);
    }

    private static async Task<JsonElement> ReceiveAlertAsync(string permission)
    {
        var caller = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AdminApiKeyPermission.PermissionClaimType, permission)], "ApiKey"));
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        provider.GetWindowAsync(RealtimeFamily.Alerts, Arg.Any<CancellationToken>())
            .Returns(new RealtimeLogWindow(RealtimeFamily.Alerts, 1, 1));
        var subscribed = new TaskCompletionSource<RealtimeSubscriptionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Subscribe(Arg.Do<RealtimeSubscriptionRequest>(request => subscribed.SetResult(request)))
            .Returns(Substitute.For<IRealtimeSubscription>());
        await using var broadcaster = new RealtimeAlertNotificationBroadcaster(
            provider, NullLogger<RealtimeAlertNotificationBroadcaster>.Instance);
        await using var app = await StartAsync(broadcaster, caller);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await app.GetTestServer().CreateWebSocketClient()
            .ConnectAsync(new Uri("ws://localhost/alerts?cursor=alerts:1"), timeout.Token);
        var request = await subscribed.Task.WaitAsync(timeout.Token);

        request.Writer.TryWrite(new RealtimeDelivery.Event(new RealtimeEvent(
            RealtimeFamily.Alerts, 2, "roads", "alert", JsonSerializer.SerializeToElement(Alert(), JsonSerializerOptions.Web), DateTimeOffset.UtcNow)));

        var buffer = new byte[4096];
        var frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
        request.Writer.TryComplete();
        return JsonElement.Parse(buffer.AsSpan(0, frame.Count));
    }

    private static async Task<WebApplication> StartAsync(RealtimeAlertNotificationBroadcaster broadcaster, ClaimsPrincipal caller)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/alerts", (Delegate)((HttpContext context) =>
        {
            context.User = caller;
            return StreamingOperationsEndpoints.HandleAlertStream(broadcaster, context);
        }));
        await app.StartAsync();
        return app;
    }

    private static AlertEventEnvelope Alert() => new()
    {
        DedupeKey = "speeding",
        RuleId = 7,
        ServiceId = "roads",
        LayerId = 0,
        ObjectId = 1,
        TriggerType = AlertTriggerType.Enter,
        Generation = 1,
        Severity = AlertSeverity.Warning,
        OccurredAt = DateTimeOffset.UnixEpoch,
        PayloadJson = JsonSerializer.Serialize(new
        {
            ruleName = "Speeding",
            attributes = new { name = FeatureName },
            geometryWkbHex = FeatureGeometry,
        }),
    };
}
