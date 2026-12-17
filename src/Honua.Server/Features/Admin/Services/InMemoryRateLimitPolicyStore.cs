// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Core.Features.RateLimiting.Domain;

namespace Honua.Server.Features.Admin.Services;

internal sealed class InMemoryRateLimitPolicyStore : IUniqueRateLimitPolicyStore
{
    private readonly ConcurrentDictionary<Guid, RateLimitPolicy> _policies = new();
    private readonly Lock _writeGate = new();

    public Task<IReadOnlyList<RateLimitPolicy>> ListPoliciesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RateLimitPolicy> result = _policies.Values.ToList().AsReadOnly();
        return Task.FromResult(result);
    }

    public Task<RateLimitPolicy?> GetPolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        _policies.TryGetValue(policyId, out var policy);
        return Task.FromResult(policy);
    }

    public Task<RateLimitPolicy> CreatePolicyAsync(RateLimitPolicy policy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_writeGate)
        {
            if (!_policies.TryAdd(policy.PolicyId, policy))
            {
                throw new InvalidOperationException($"Policy with ID '{policy.PolicyId}' already exists.");
            }
        }

        return Task.FromResult(policy);
    }

    public Task<RateLimitPolicy> CreateUniquePolicyAsync(RateLimitPolicy policy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_writeGate)
        {
            if (RateLimitPolicyUniqueness.FindConflictingEnabled(_policies.Values, policy) is { } existing)
            {
                throw new DuplicateRateLimitPolicyException(existing);
            }

            if (!_policies.TryAdd(policy.PolicyId, policy))
            {
                throw new InvalidOperationException($"Policy with ID '{policy.PolicyId}' already exists.");
            }
        }

        return Task.FromResult(policy);
    }

    public Task<RateLimitPolicy?> UpdatePolicyAsync(Guid policyId, Func<RateLimitPolicy, RateLimitPolicy> update, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_writeGate)
        {
            if (!_policies.TryGetValue(policyId, out var current))
            {
                return Task.FromResult<RateLimitPolicy?>(null);
            }

            var updated = update(current);
            _policies[policyId] = updated;
            return Task.FromResult<RateLimitPolicy?>(updated);
        }
    }

    public Task<RateLimitPolicy?> UpdateUniquePolicyAsync(Guid policyId, Func<RateLimitPolicy, RateLimitPolicy> update, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_writeGate)
        {
            if (!_policies.TryGetValue(policyId, out var current))
            {
                return Task.FromResult<RateLimitPolicy?>(null);
            }

            var updated = update(current);
            if (RateLimitPolicyUniqueness.FindConflictingEnabled(_policies.Values, updated) is { } existing)
            {
                throw new DuplicateRateLimitPolicyException(existing);
            }

            _policies[policyId] = updated;
            return Task.FromResult<RateLimitPolicy?>(updated);
        }
    }

    public Task<bool> DeletePolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_writeGate)
        {
            return Task.FromResult(_policies.TryRemove(policyId, out _));
        }
    }

    public Task<RateLimitStatus?> GetStatusAsync(string key, CancellationToken cancellationToken = default)
    {
        var policy = _policies.Values.FirstOrDefault(p =>
            p.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && p.Enabled);

        if (policy == null)
        {
            return Task.FromResult<RateLimitStatus?>(null);
        }

        // Placeholder: a real implementation would check actual request counters.
        var status = new RateLimitStatus
        {
            PolicyId = policy.PolicyId,
            Key = key,
            RequestsConsumed = 0,
            RequestsRemaining = policy.RequestsPerWindow,
            WindowResetsAt = DateTimeOffset.UtcNow.Add(policy.WindowDuration),
        };

        return Task.FromResult<RateLimitStatus?>(status);
    }
}
