// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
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
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Realtime;

// Cross-host realtime authorization acceptance tests: secured layer isolation from anonymous
// subscribers, row-level security predicate filtering, and field-mask projection across two hosts.
[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.SecurityTesting)]
public sealed class TwoHostRealtimeSecurityTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task SecuredLayer_NeverReachesAnonymousSubscriber_AcrossTwoHosts()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SecurityTriggers), cts.Token);
        ConfigureLayers(pair);
        await WarmFeatureRelaysAsync(pair, cts.Token);
        await AssertAnonymousRejectedOnSecuredRoutesAsync(pair.TaskB, cts.Token);

        var marker = $"sec-{Guid.NewGuid():N}";
        using var anonymous = pair.TaskB.CreateClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            anonymous, new SseRequestSpec { Path = "/api/v1/streaming/features?layers=0" }, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        await SseEventReader.WaitForEventAsync(reader, "status", cts.Token);

        await WriteSecuredLayerEditsAsync(pair.TaskA, marker, cts.Token);
        using var adminA = pair.TaskA.CreateAdminClient();
        await TwoHostFeatureHarness.AddAsync(adminA, $"{marker}-public", cts.Token);
        var frames = await ReadUntilMarkerAsync(reader, $"{marker}-public", cts.Token);
        frames.Should().ContainSingle();
        frames[0].Data.Should().NotContain($"{marker}-secured");
    }

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task RowPolicyPredicate_OnCrossHostEvents_DeliversPermittedRowsOnly()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SecurityTriggers), cts.Token);
        ConfigureReaderLayer(pair);
        await WarmFeatureRelaysAsync(pair, cts.Token);
        var role = $"rls-{Guid.NewGuid():N}";
        var alice = $"alice-{Guid.NewGuid():N}";
        var policyId = await CreateRlsPolicyAsync(pair.TaskA, role, cts.Token);
        try
        {
            await AssertRlsFilteringAcrossHostsAsync(pair, new(role, alice), cts.Token);
        }
        finally
        {
            await DeleteRlsPolicyAsync(pair.TaskA, policyId, CancellationToken.None);
        }
    }

    [IntegrationTest(Timeout = 240000)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task FieldMask_OnCrossHostEvents_ProjectsWithoutMaskedFields()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        await using var pair = await TwoHostPair.StartAsync(new(TwoHostProfile.SecurityTriggers), cts.Token);
        ConfigureReaderLayer(pair);
        await WarmFeatureRelaysAsync(pair, cts.Token);
        var role = $"mask-{Guid.NewGuid():N}";
        var policyId = await CreateFieldMaskPolicyAsync(pair.TaskA, role, cts.Token);
        try
        {
            await AssertFieldMaskAcrossHostsAsync(pair, role, cts.Token);
        }
        finally
        {
            await DeleteFieldMaskPolicyAsync(pair.TaskA, policyId, CancellationToken.None);
        }
    }

    private sealed record RlsCase(string Role, string Subject);

    private static void ConfigureLayers(TwoHostPair pair)
    {
        TwoHostFeatureHarness.EnableEditing(pair.TaskA);
        TwoHostFeatureHarness.EnableEditing(pair.TaskB);
        var publicPolicy = new AccessPolicy { AllowAnonymous = true };
        var securedPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["reader"] };
        pair.TaskA.UpdateV2ResourceMetadata(0, accessPolicy: publicPolicy);
        pair.TaskB.UpdateV2ResourceMetadata(0, accessPolicy: publicPolicy);
        pair.TaskA.UpdateV2ResourceMetadata(1, accessPolicy: securedPolicy);
        pair.TaskB.UpdateV2ResourceMetadata(1, accessPolicy: securedPolicy);
    }

    private static void ConfigureReaderLayer(TwoHostPair pair)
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

    private static async Task AssertAnonymousRejectedOnSecuredRoutesAsync(WebAppFixture taskB, CancellationToken ct)
    {
        using var anonymous = taskB.CreateClient();
        foreach (var path in new[] { "/api/v1/streaming/features", "/api/v1/streaming/features?layers=1" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd("text/event-stream");
            using var response = await anonymous.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    private static async Task WriteSecuredLayerEditsAsync(WebAppFixture taskA, string marker, CancellationToken ct)
    {
        using var admin = taskA.CreateAdminClient();
        var json = $$$"""{"adds":[{"attributes":{"name":"{{{marker}}}-secured-http"},"geometry":{"x":-122.4,"y":37.7}}]}""";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await admin.PostAsync("/rest/services/test/FeatureServer/1/applyEdits", content, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await taskA.InsertFeatureAsync(1, $"{marker}-secured-sql", ct);
    }

    private static async Task<Guid> CreateRlsPolicyAsync(WebAppFixture host, string role, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>();
        var created = await store.CreatePolicyAsync(new RlsPolicy
        {
            Role = role,
            Service = "*",
            Layer = "*",
            Attribute = "name",
            ClaimType = "preferred_username",
            Comparison = RlsComparison.Equals
        }, ct);
        return created.PolicyId;
    }

    private static async Task DeleteRlsPolicyAsync(WebAppFixture host, Guid policyId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().DeletePolicyAsync(policyId, ct);
    }

    private static async Task AssertRlsFilteringAcrossHostsAsync(
        TwoHostPair pair, RlsCase rls, CancellationToken ct)
    {
        var token = await TwoHostPortalAuth.IssueTokenAsync(pair.TaskA, new(rls.Subject, [rls.Role]), ct);
        using var clientB = pair.TaskB.CreateClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            clientB, new SseRequestSpec { Path = "/api/v1/streaming/features?layers=0", BearerToken = token }, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);

        using var adminA = pair.TaskA.CreateAdminClient();
        await TwoHostFeatureHarness.AddAsync(adminA, $"bob-forbidden-{Guid.NewGuid():N}", ct);
        await pair.TaskA.InsertFeatureAsync(0, $"bob-sql-{Guid.NewGuid():N}", ct);
        await TwoHostFeatureHarness.AddAsync(adminA, rls.Subject, ct);
        await pair.TaskA.InsertFeatureAsync(0, rls.Subject, ct);

        var frames = await ReadFeatureFramesAsync(reader, 2, ct);
        frames.Should().OnlyContain(frame => frame.Data.Contains(rls.Subject, StringComparison.Ordinal));
        frames.Should().NotContain(frame => frame.Data.Contains("bob-", StringComparison.Ordinal));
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

    private static async Task AssertFieldMaskAcrossHostsAsync(
        TwoHostPair pair, string role, CancellationToken ct)
    {
        var token = await TwoHostPortalAuth.IssueTokenAsync(pair.TaskA, new($"user-{Guid.NewGuid():N}", [role]), ct);
        using var clientB = pair.TaskB.CreateClient();
        using var response = await TwoHostPortalAuth.OpenSseAsync(
            clientB, new SseRequestSpec { Path = "/api/v1/streaming/features?layers=0", BearerToken = token }, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await SseEventReader.WaitForEventAsync(reader, "status", ct);

        var marker = $"masked-{Guid.NewGuid():N}";
        await pair.TaskA.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ObjectId = 88101,
            Operation = "update",
            Protocol = "rest",
            RequestId = marker,
            PropertiesJson = $$$"""{"name":"{{{marker}}}","description":"top-secret-value"}""",
            ChangedAttributes = new Dictionary<string, object?> { ["name"] = marker, ["description"] = "top-secret-delta" }
        }, ct);

        var frames = await ReadUntilMarkerAsync(reader, marker, ct);
        using var doc = JsonDocument.Parse(frames[^1].Data);
        doc.RootElement.GetProperty("attributes").TryGetProperty("name", out var visible).Should().BeTrue();
        visible.GetString().Should().Be(marker);
        doc.RootElement.GetProperty("attributes").TryGetProperty("description", out _).Should().BeFalse();
        frames[^1].Data.Should().NotContain("top-secret");
    }

    private static async Task<IReadOnlyList<SseEventFrame>> ReadFeatureFramesAsync(
        StreamReader reader, int count, CancellationToken ct)
    {
        var frames = new List<SseEventFrame>(count);
        while (frames.Count < count)
        {
            var frame = await SseEventReader.ReadNextAsync(reader, ct);
            frame.Should().NotBeNull("feature stream ended before expected permitted frames arrived");
            if (frame!.EventName == "feature-change")
            {
                frames.Add(frame);
            }
        }

        return frames;
    }

    private static async Task<IReadOnlyList<SseEventFrame>> ReadUntilMarkerAsync(
        StreamReader reader, string marker, CancellationToken ct)
    {
        var frames = new List<SseEventFrame>();
        while (await SseEventReader.ReadNextAsync(reader, ct) is { } frame)
        {
            if (frame.EventName != "feature-change")
            {
                continue;
            }

            frames.Add(frame);
            if (frame.Data.Contains(marker, StringComparison.Ordinal))
            {
                return frames;
            }
        }

        throw new EndOfStreamException($"Stream ended before sentinel '{marker}' arrived.");
    }
}
