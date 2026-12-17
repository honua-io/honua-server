// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.RateLimiting.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class InMemoryRateLimitPolicyStoreUniquenessTests
{
    [UnitTest]
    public async Task CreateUniquePolicyAsync_DuplicateEnabledCaseInsensitive_ThrowsNamingExisting()
    {
        var store = new InMemoryRateLimitPolicyStore();
        var existing = await store.CreateUniquePolicyAsync(EnabledPolicy("tenant", "Acme"));

        var act = () => store.CreateUniquePolicyAsync(EnabledPolicy("TENANT", "acme"));

        var ex = await act.Should().ThrowAsync<DuplicateRateLimitPolicyException>();
        ex.Which.ExistingPolicy.PolicyId.Should().Be(existing.PolicyId);
        ex.Which.Message.Should().Contain(existing.PolicyId.ToString("D"));
    }

    [UnitTest]
    public async Task UpdateUniquePolicyAsync_EnablingShadowedPolicy_ThrowsWithoutMutating()
    {
        var store = new InMemoryRateLimitPolicyStore();
        var active = await store.CreateUniquePolicyAsync(EnabledPolicy("tenant", "acme"));
        var staged = await store.CreateUniquePolicyAsync(DisabledPolicy("tenant", "acme"));

        var act = () => store.UpdateUniquePolicyAsync(
            staged.PolicyId,
            current => new RateLimitPolicy
            {
                PolicyId = current.PolicyId,
                Name = current.Name,
                Scope = current.Scope,
                Key = current.Key,
                RequestsPerWindow = current.RequestsPerWindow,
                WindowDuration = current.WindowDuration,
                Enabled = true,
            });

        var ex = await act.Should().ThrowAsync<DuplicateRateLimitPolicyException>();
        ex.Which.ExistingPolicy.PolicyId.Should().Be(active.PolicyId);
        (await store.GetPolicyAsync(staged.PolicyId))!.Enabled.Should().BeFalse();
    }

    [UnitTest]
    public async Task CreateUniquePolicyAsync_ConcurrentDuplicateEnabled_AdmitsOnlyOne()
    {
        var store = new InMemoryRateLimitPolicyStore();
        var succeeded = 0;
        var conflicts = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                await store.CreateUniquePolicyAsync(EnabledPolicy("api-key", "shared-key"));
                Interlocked.Increment(ref succeeded);
            }
            catch (DuplicateRateLimitPolicyException)
            {
                Interlocked.Increment(ref conflicts);
            }
        }));

        succeeded.Should().Be(1);
        conflicts.Should().Be(7);
        (await store.ListPoliciesAsync()).Should().ContainSingle();
    }

    private static RateLimitPolicy EnabledPolicy(string scope, string key) => new()
    {
        Name = $"policy-{Guid.NewGuid():N}",
        Scope = scope,
        Key = key,
        RequestsPerWindow = 100,
        WindowDuration = TimeSpan.FromMinutes(1),
        Enabled = true,
    };

    private static RateLimitPolicy DisabledPolicy(string scope, string key) => new()
    {
        Name = $"policy-{Guid.NewGuid():N}",
        Scope = scope,
        Key = key,
        RequestsPerWindow = 100,
        WindowDuration = TimeSpan.FromMinutes(1),
        Enabled = false,
    };
}
