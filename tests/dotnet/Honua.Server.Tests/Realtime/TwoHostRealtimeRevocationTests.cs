// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Events;
using Honua.Server.Tests.Features.Streaming;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Realtime;

// Cross-host event-driven revocation acceptance tests: RBAC permission revocation, dynamic
// policy tightening, and credential sign-out on task A propagate via PostgreSQL security triggers
// to filter or close an active stream on task B within 1 second (with the backstop set to 5 minutes).
[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.SecurityTesting)]
public sealed class TwoHostRealtimeRevocationTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RevocationTarget = TimeSpan.FromSeconds(1);

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task PermissionRevocation_OnTaskA_ClosesStreamOnTaskB_WithinOneSecond()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SecurityTriggers), cts.Token);
        ConfigureRbacLayer(pair);
        await WarmFeatureRelaysAsync(pair, cts.Token);
        var role = await CreateLayerGrantRoleAsync(pair.TaskA, cts.Token);
        try
        {
            await VerifyRoleRevocationClosesStreamAsync(pair, role, cts.Token);
        }
        finally
        {
            await DeleteRoleAsync(pair.TaskA, role.RoleId, CancellationToken.None);
        }
    }

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task FieldMaskAdded_OnTaskA_FiltersOpenStreamOnTaskB_WithinOneSecond()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SecurityTriggers), cts.Token);
        ConfigureAuthenticatedLayer(pair);
        await WarmFeatureRelaysAsync(pair, cts.Token);
        var role = $"dynmask-{Guid.NewGuid():N}";
        Guid? policyId = null;
        try
        {
            policyId = await VerifyDynamicMaskingAsync(pair, role, cts.Token);
        }
        finally
        {
            if (policyId is { } id)
            {
                await DeleteFieldMaskPolicyAsync(pair.TaskA, id, CancellationToken.None);
            }
        }
    }

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task SignOut_OnTaskA_ClosesStreamOnTaskB_WithinOneSecond()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SecurityTriggers), cts.Token);
        ConfigureAuthenticatedLayer(pair);
        await WarmFeatureRelaysAsync(pair, cts.Token);

        var token = await TwoHostPortalAuth.IssueTokenAsync(pair.TaskA, new($"signout-{Guid.NewGuid():N}", ["reader"]), ct: cts.Token);
        using var clientB = pair.TaskB.CreateClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            clientB, new SseRequestSpec { Path = "/api/v1/streaming/features?layers=0", BearerToken = token }, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        await SseEventReader.WaitForEventAsync(reader, "status", cts.Token);
        await ConfirmLiveDeliveryAsync(pair.TaskA, reader, cts.Token);

        var stopwatch = Stopwatch.StartNew();
        await pair.TaskA.GetService<IPortalTokenIssuer>().RevokeAsync(token, cts.Token);
        var postEdit = await PublishChangeAsync(pair.TaskA, new("after-signout", 88202), cts.Token);
        await AssertClosedWithinTargetAsync(reader, new(stopwatch, postEdit.Cursor), cts.Token);
    }

    private sealed record CloseAssertion(Stopwatch Elapsed, long ForbiddenCursor);

    private sealed record ChangeDraft(string Marker, long ObjectId);

    private static void ConfigureRbacLayer(TwoHostPair pair)
    {
        TwoHostFeatureHarness.EnableEditing(pair.TaskA);
        TwoHostFeatureHarness.EnableEditing(pair.TaskB);
        var policy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["rbac-required-role"] };
        pair.TaskA.UpdateV2ResourceMetadata(0, accessPolicy: policy);
        pair.TaskB.UpdateV2ResourceMetadata(0, accessPolicy: policy);
    }

    private static void ConfigureAuthenticatedLayer(TwoHostPair pair)
    {
        TwoHostFeatureHarness.EnableEditing(pair.TaskA);
        TwoHostFeatureHarness.EnableEditing(pair.TaskB);
        var policy = new AccessPolicy { AllowAnonymous = false };
        pair.TaskA.UpdateV2ResourceMetadata(0, accessPolicy: policy);
        pair.TaskB.UpdateV2ResourceMetadata(0, accessPolicy: policy);
    }

    private static async Task WarmFeatureRelaysAsync(TwoHostPair pair, CancellationToken ct)
    {
        using var admin = pair.TaskA.CreateAdminClient();
        await TwoHostFeatureHarness.AddAsync(admin, $"warmup-{Guid.NewGuid():N}", ct);
        await TwoHostFeatureHarness.WaitForRelayAsync(pair.TaskA, ct);
        await TwoHostFeatureHarness.WaitForRelayAsync(pair.TaskB, ct);
    }

    private static async Task<RoleDefinition> CreateLayerGrantRoleAsync(WebAppFixture host, CancellationToken ct)
    {
        var layerName = ResolveLayerZeroName(host);
        await using var scope = host.Services.CreateAsyncScope();
        var roles = scope.ServiceProvider.GetRequiredService<IRoleStore>();
        return await roles.CreateRoleAsync(new RoleDefinition
        {
            Name = $"rt-revoke-{Guid.NewGuid():N}",
            Permissions = [new PermissionGrant { Service = "test", Layer = layerName, Operation = "query" }]
        }, ct);
    }

    private static string ResolveLayerZeroName(WebAppFixture host)
    {
        var graph = host.GetCurrentV2GraphSnapshot().Graph;
        var publication = graph.Publications.First(pub => pub.LayerIndex == 0);
        return graph.Resources.First(res => res.Metadata.Id == publication.ResourceId).Metadata.Name;
    }

    private static async Task DeleteRoleAsync(WebAppFixture host, Guid roleId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRoleStore>().DeleteRoleAsync(roleId, ct);
    }

    private static async Task VerifyRoleRevocationClosesStreamAsync(
        TwoHostPair pair, RoleDefinition role, CancellationToken ct)
    {
        var token = await TwoHostPortalAuth.IssueTokenAsync(pair.TaskA, new($"user-{Guid.NewGuid():N}", [role.Name]), ct);
        using var clientB = pair.TaskB.CreateClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            clientB, new SseRequestSpec { Path = "/api/v1/streaming/features?layers=0", BearerToken = token }, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);
        await ConfirmLiveDeliveryAsync(pair.TaskA, reader, ct);

        var stopwatch = Stopwatch.StartNew();
        await RevokeRolePermissionsAsync(pair.TaskA, role.RoleId, ct);
        var postRevoke = await PublishChangeAsync(pair.TaskA, new("after-revoke", 88201), ct);
        await AssertClosedWithinTargetAsync(reader, new(stopwatch, postRevoke.Cursor), ct);
    }

    private static async Task RevokeRolePermissionsAsync(WebAppFixture host, Guid roleId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRoleStore>().SetPermissionsAsync(roleId, [], ct);
    }

    private static async Task<Guid> VerifyDynamicMaskingAsync(
        TwoHostPair pair, string role, CancellationToken ct)
    {
        var token = await TwoHostPortalAuth.IssueTokenAsync(pair.TaskA, new($"masker-{Guid.NewGuid():N}", [role]), ct);
        using var clientB = pair.TaskB.CreateClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            clientB, new SseRequestSpec { Path = "/api/v1/streaming/features?layers=0", BearerToken = token }, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);

        var beforeMarker = $"unmasked-{Guid.NewGuid():N}";
        await PublishChangeAsync(pair.TaskA, new(beforeMarker, 88210), ct);
        var beforeFrame = await WaitForMarkerAsync(reader, beforeMarker, ct);
        beforeFrame.Data.Should().Contain("secret-payload");

        var policyId = await CreateFieldMaskPolicyAsync(pair.TaskA, role, ct);
        await AssertMaskAppliedWithinTargetAsync(pair.TaskA, reader, ct);
        return policyId;
    }

    private static async Task AssertMaskAppliedWithinTargetAsync(
        WebAppFixture taskA, StreamReader reader, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed <= RevocationTarget)
        {
            var marker = $"masked-{Guid.NewGuid():N}";
            await PublishChangeAsync(taskA, new(marker, 88211), ct);
            var frame = await WaitForMarkerAsync(reader, marker, ct);
            if (!frame.Data.Contains("secret-payload", StringComparison.Ordinal))
            {
                stopwatch.Elapsed.Should().BeLessThanOrEqualTo(RevocationTarget);
                return;
            }

            await Task.Delay(50, ct);
        }

        Assert.Fail("Field mask policy created on task A did not filter task B's open stream within 1 second.");
    }

    private static async Task<Guid> CreateFieldMaskPolicyAsync(WebAppFixture host, string role, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var created = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = role,
            Service = "*",
            Layer = "*",
            Attribute = "description"
        }, ct);
        return created.PolicyId;
    }

    private static async Task DeleteFieldMaskPolicyAsync(WebAppFixture host, Guid policyId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(policyId, ct);
    }

    private static async Task ConfirmLiveDeliveryAsync(
        WebAppFixture taskA, StreamReader reader, CancellationToken ct)
    {
        var marker = $"live-{Guid.NewGuid():N}";
        await PublishChangeAsync(taskA, new(marker, 88200), ct);
        await WaitForMarkerAsync(reader, marker, ct);
    }

    private static Task<FeatureChangeEvent> PublishChangeAsync(
        WebAppFixture taskA, ChangeDraft draft, CancellationToken ct)
        => taskA.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ObjectId = draft.ObjectId,
            Operation = "update",
            Protocol = "rest",
            RequestId = draft.Marker,
            PropertiesJson = $$$"""{"name":"{{{draft.Marker}}}","description":"secret-payload"}""",
            ChangedAttributes = new Dictionary<string, object?>
            {
                ["name"] = draft.Marker,
                ["description"] = "secret-payload"
            }
        }, ct);

    private static async Task<SseEventFrame> WaitForMarkerAsync(
        StreamReader reader, string marker, CancellationToken ct)
    {
        while (await SseEventReader.ReadNextAsync(reader, ct) is { } frame)
        {
            if (frame.EventName == "feature-change" && frame.Data.Contains(marker, StringComparison.Ordinal))
            {
                return frame;
            }
        }

        throw new EndOfStreamException($"Stream ended before marker '{marker}' arrived.");
    }

    private static async Task AssertClosedWithinTargetAsync(
        StreamReader reader, CloseAssertion check, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var sawTerminal = false;
        while (await SseEventReader.ReadNextAsync(reader, deadline.Token) is { } frame)
        {
            AssertNotPostRevocationChange(frame, check.ForbiddenCursor);
            if (frame.EventName == "status" && frame.Data.Contains("authorization-ended", StringComparison.Ordinal))
            {
                sawTerminal = true;
            }
        }

        check.Elapsed.Stop();
        sawTerminal.Should().BeTrue("revocation must emit the terminal authorization-ended frame");
        check.Elapsed.Elapsed.Should().BeLessThanOrEqualTo(
            RevocationTarget,
            "cross-host revocation must close the remote stream within 1 second");
    }

    private static void AssertNotPostRevocationChange(SseEventFrame frame, long forbiddenCursor)
    {
        if (frame.EventName != "feature-change")
        {
            return;
        }

        using var doc = JsonDocument.Parse(frame.Data);
        var cursor = doc.RootElement.GetProperty("cursor").GetInt64();
        cursor.Should().BeLessThan(forbiddenCursor, "no frame after the revocation commit may be delivered");
    }
}
