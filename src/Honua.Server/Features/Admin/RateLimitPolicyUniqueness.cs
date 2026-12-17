// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Core.Features.RateLimiting.Domain;

namespace Honua.Server.Features.Admin;

internal interface IUniqueRateLimitPolicyStore : IRateLimitPolicyStore
{
    Task<RateLimitPolicy> CreateUniquePolicyAsync(RateLimitPolicy policy, CancellationToken cancellationToken = default);

    Task<RateLimitPolicy?> UpdateUniquePolicyAsync(
        Guid policyId,
        Func<RateLimitPolicy, RateLimitPolicy> update,
        CancellationToken cancellationToken = default);
}

internal readonly record struct RateLimitPolicyUpdate(Guid PolicyId, Func<RateLimitPolicy, RateLimitPolicy> Apply);

internal sealed class DuplicateRateLimitPolicyException(RateLimitPolicy existingPolicy)
    : InvalidOperationException(RateLimitPolicyUniqueness.FormatConflictMessage(existingPolicy))
{
    public RateLimitPolicy ExistingPolicy { get; } = existingPolicy;
}

internal static class RateLimitPolicyUniqueness
{
    public static RateLimitPolicy? FindConflictingEnabled(
        IEnumerable<RateLimitPolicy> policies,
        RateLimitPolicy candidate)
    {
        if (!candidate.Enabled)
        {
            return null;
        }

        return policies.FirstOrDefault(existing =>
            existing.Enabled
            && existing.PolicyId != candidate.PolicyId
            && string.Equals(existing.Scope, candidate.Scope, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Key, candidate.Key, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ValidateCandidate(IReadOnlyList<RateLimitPolicy> policies, RateLimitPolicy candidate)
        => FindConflictingEnabled(policies, candidate) is { } existing
            ? FormatConflictMessage(existing)
            : null;

    public static string FormatConflictMessage(RateLimitPolicy existingPolicy)
        => $"An enabled rate-limit policy ({existingPolicy.PolicyId:D}) already exists for scope '{existingPolicy.Scope}' and key '{existingPolicy.Key}'. Disable or update that policy before enabling another.";

    public static async Task<RateLimitPolicy> CreateAsync(
        IRateLimitPolicyStore store,
        RateLimitPolicy policy,
        CancellationToken cancellationToken)
    {
        if (store is IUniqueRateLimitPolicyStore uniqueStore)
        {
            return await uniqueStore.CreateUniquePolicyAsync(policy, cancellationToken).ConfigureAwait(false);
        }

        if (policy.Enabled)
        {
            var existing = await store.ListPoliciesAsync(cancellationToken).ConfigureAwait(false);
            if (FindConflictingEnabled(existing, policy) is { } conflict)
            {
                throw new DuplicateRateLimitPolicyException(conflict);
            }
        }

        return await store.CreatePolicyAsync(policy, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<RateLimitPolicy?> UpdateAsync(
        IRateLimitPolicyStore store,
        RateLimitPolicyUpdate update,
        CancellationToken cancellationToken)
    {
        if (store is IUniqueRateLimitPolicyStore uniqueStore)
        {
            return await uniqueStore.UpdateUniquePolicyAsync(update.PolicyId, update.Apply, cancellationToken).ConfigureAwait(false);
        }

        var existingPolicies = await store.ListPoliciesAsync(cancellationToken).ConfigureAwait(false);
        return await store.UpdatePolicyAsync(update.PolicyId, existing =>
        {
            var updated = update.Apply(existing);
            if (FindConflictingEnabled(existingPolicies, updated) is { } conflict)
            {
                throw new DuplicateRateLimitPolicyException(conflict);
            }

            return updated;
        }, cancellationToken).ConfigureAwait(false);
    }
}
