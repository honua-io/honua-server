// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Infrastructure.Authentication;

internal sealed partial class RowLevelSecurityFilterSource
{
    public bool CanResolveWith(IFieldMaskSource fieldSource)
        => _httpContextAccessor.HttpContext is not null
           && fieldSource is FieldMaskSource masks
           && masks.HasSameContext(_httpContextAccessor, _graphProvider, _rbacOptions, _backgroundServices)
           && _policyStore is ICombinedReadPolicyStore combined
           && combined.CanResolveWith(masks.PolicyStore);

    public async Task<ReadSecurityResolution> ResolveCombinedAsync(
        MetadataV2Object resource,
        IFieldMaskSource fieldSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanResolveWith(fieldSource))
        {
            throw new ArgumentException(
                "The registered row and field sources cannot resolve together.",
                nameof(fieldSource));
        }

        var layer = resource.Metadata.Name;
        if (string.IsNullOrWhiteSpace(layer))
        {
            return new ReadSecurityResolution(null, ImmutableArray<string>.Empty);
        }

        var principal = ResolvePrincipal();
        var roles = principal is null
            ? (IReadOnlyList<string>)[]
            : RbacRoleClaims.Enumerate(
                principal,
                _rbacOptions,
                _httpContextAccessor.HttpContext?.RequestServices ?? _backgroundServices);
        var services = await ResolveServiceNamesAsync(resource, cancellationToken).ConfigureAwait(false);
        var policies = await ((ICombinedReadPolicyStore)_policyStore).GetEffectiveReadPoliciesAsync(
            ((FieldMaskSource)fieldSource).PolicyStore,
            roles,
            services,
            layer,
            cancellationToken).ConfigureAwait(false);
        var fallbackMode = principal is not null && IsExemptFromUnmatchedFallback(principal, roles)
            ? UnmatchedPolicyFallback.AdminBypass
            : UnmatchedPolicyFallback.FailClosed;
        var filter = principal is null
            ? ResolvePrincipalLessRowFilter(policies)
            : ResolveCombinedRowFilter(policies, new CombinedRowResolutionContext(principal, resource, fallbackMode));
        var masked = ResolveCombinedMaskedFields(policies, fallbackMode);
        ((FieldMaskSource)fieldSource).RefuseObjectIdMask(resource, masked);
        return new ReadSecurityResolution(filter, masked);
    }

    private enum UnmatchedPolicyFallback
    {
        FailClosed,
        AdminBypass,
    }

    private readonly record struct CombinedRowResolutionContext(
        ClaimsPrincipal Principal,
        MetadataV2Object Resource,
        UnmatchedPolicyFallback Fallback);

    private static SqlFragment? ResolvePrincipalLessRowFilter(EffectiveReadPolicies policies)
        => policies.HasAnyLayerRowPolicies || policies.RowPolicies.Count > 0
            ? BuildFailClosedPredicate().Sql
            : null;

    private SqlFragment? ResolveCombinedRowFilter(
        EffectiveReadPolicies policies,
        CombinedRowResolutionContext context)
    {
        if (policies.RowPolicies.Count == 0)
        {
            return context.Fallback == UnmatchedPolicyFallback.FailClosed && policies.HasAnyLayerRowPolicies
                ? BuildFailClosedPredicate().Sql
                : null;
        }

        if (context.Fallback == UnmatchedPolicyFallback.FailClosed
            && !ReadPolicyScopeRules.HasNamedRoleMatch(policies.RowPolicies)
            && policies.HasScopedNamedRoleRowPolicies)
        {
            return BuildFailClosedPredicate().Sql;
        }

        SqlFragment? filter = null;
        foreach (var policy in policies.RowPolicies)
        {
            var (_, predicate) = BuildPredicate(policy, context.Principal, context.Resource);
            filter = filter is null ? predicate : AndFragments(filter, predicate);
        }

        return filter;
    }

    private static ImmutableArray<string> ResolveCombinedMaskedFields(
        EffectiveReadPolicies policies,
        UnmatchedPolicyFallback fallback)
    {
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddAttributes(fields, policies.FieldPolicies);

        if (fallback == UnmatchedPolicyFallback.FailClosed
            && !ReadPolicyScopeRules.HasNamedRoleMatch(policies.FieldPolicies)
            && policies.AllLayerFieldPolicies is { Count: > 0 } allLayerFields)
        {
            // A role='*' mask must not disable the unmatched-caller mask union when named-role masks protect the layer.
            AddAttributes(fields, allLayerFields.Where(static policy =>
                ReadPolicyScopeRules.IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer)));
        }

        return fields.Count == 0 ? ImmutableArray<string>.Empty : fields.ToImmutableArray();
    }

    private static void AddAttributes(HashSet<string> fields, IEnumerable<FieldMaskPolicy> policies)
    {
        foreach (var policy in policies)
        {
            if (!string.IsNullOrWhiteSpace(policy.Attribute))
            {
                fields.Add(policy.Attribute.Trim());
            }
        }
    }
}
