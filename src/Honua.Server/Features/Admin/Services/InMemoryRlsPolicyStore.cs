// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;

namespace Honua.Server.Features.Admin.Services;

internal sealed class InMemoryRlsPolicyStore : IRlsPolicyStore
{
    private readonly ConcurrentDictionary<Guid, RlsPolicy> _policies = new();
    private readonly Lock _writeGate = new();

    public Task<IReadOnlyList<RlsPolicy>> ListPoliciesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RlsPolicy> result = _policies.Values
            .OrderByDescending(p => p.CreatedAt)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<RlsPolicy?> GetPolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
        => Task.FromResult(_policies.TryGetValue(policyId, out var policy) ? policy : null);

    public Task<RlsPolicy> CreatePolicyAsync(RlsPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);

        lock (_writeGate)
        {
            var duplicate = _policies.Values.Any(existing =>
                string.Equals(existing.Role, policy.Role, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Service, policy.Service, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Layer, policy.Layer, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Attribute, policy.Attribute, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.ClaimType, policy.ClaimType, StringComparison.OrdinalIgnoreCase));
            if (duplicate)
            {
                throw new DuplicateReadPolicyException(
                    $"An RLS policy for role '{policy.Role}', service '{policy.Service}', layer '{policy.Layer}', attribute '{policy.Attribute}', claim '{policy.ClaimType}' already exists.");
            }

            if (!_policies.TryAdd(policy.PolicyId, policy))
            {
                throw new DuplicateReadPolicyException(
                    $"An RLS policy with id '{policy.PolicyId}' already exists.");
            }
        }

        return Task.FromResult(policy);
    }

    public Task<bool> DeletePolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        lock (_writeGate)
        {
            return Task.FromResult(_policies.TryRemove(policyId, out _));
        }
    }

    public Task<IReadOnlyList<RlsPolicy>> GetEffectivePoliciesAsync(
        IReadOnlyList<string> roles,
        string service,
        string layer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roles);

        var loweredRoles = roles
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Select(static r => r.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

        IReadOnlyList<RlsPolicy> matches = _policies.Values
            .Where(p =>
                (p.Service == "*" || string.Equals(p.Service, service, StringComparison.OrdinalIgnoreCase)) &&
                (p.Layer == "*" || string.Equals(p.Layer, layer, StringComparison.OrdinalIgnoreCase)) &&
                (p.Role == "*" || loweredRoles.Contains(p.Role.Trim().ToLowerInvariant())))
            .OrderBy(p => p.CreatedAt)
            .ToList();

        return Task.FromResult(matches);
    }
}
