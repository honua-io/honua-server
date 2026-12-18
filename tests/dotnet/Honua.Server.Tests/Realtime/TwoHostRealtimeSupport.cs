// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Realtime;

// Shared setup helpers reused across the two-host realtime security, revocation, and backpressure suites.
internal static class TwoHostRealtimeSupport
{
    public static void ConfigureAuthenticatedLayerZero(TwoHostPair pair)
    {
        TwoHostFeatureHarness.EnableEditing(pair.TaskA);
        TwoHostFeatureHarness.EnableEditing(pair.TaskB);
        var policy = new AccessPolicy { AllowAnonymous = false };
        pair.TaskA.UpdateV2ResourceMetadata(0, accessPolicy: policy);
        pair.TaskB.UpdateV2ResourceMetadata(0, accessPolicy: policy);
    }

    public static async Task WarmFeatureRelaysAsync(TwoHostPair pair, CancellationToken ct)
    {
        using var admin = pair.TaskA.CreateAdminClient();
        await TwoHostFeatureHarness.AddAsync(admin, $"warmup-{Guid.NewGuid():N}", ct);
        await TwoHostFeatureHarness.WaitForRelayAsync(pair.TaskA, ct);
        await TwoHostFeatureHarness.WaitForRelayAsync(pair.TaskB, ct);
    }

    public static async Task<Guid> CreateFieldMaskPolicyAsync(WebAppFixture host, string role, CancellationToken ct)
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

    public static async Task DeleteFieldMaskPolicyAsync(WebAppFixture host, Guid policyId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(policyId, ct);
    }
}
