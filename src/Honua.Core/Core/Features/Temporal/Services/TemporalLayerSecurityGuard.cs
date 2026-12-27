// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;

namespace Honua.Core.Features.Temporal.Services;

internal sealed class TemporalLayerSecurityGuard
{
    private readonly LayerReadSecurityResolver? _readSecurity;
    private readonly IRlsPolicyStore? _rlsPolicyStore;
    private readonly IFieldMaskPolicyStore? _fieldMaskPolicyStore;
    private readonly ITemporalMaskingPolicy? _maskingPolicy;

    public TemporalLayerSecurityGuard(TemporalLayerSecurityOptions options)
    {
        _readSecurity = options.ReadSecurity;
        _rlsPolicyStore = options.RlsPolicyStore;
        _fieldMaskPolicyStore = options.FieldMaskPolicyStore;
        _maskingPolicy = options.MaskingPolicy;
    }

    public static bool HasPermanentFilter(
        MetadataV2GraphSnapshot? snapshot,
        MetadataV2Object resource,
        MetadataV2Layer publication)
        => snapshot is not null
            ? LayerReadSecurityTarget.ForLayer(snapshot, resource, publication).HasPermanentFilter
            : !string.IsNullOrWhiteSpace(publication.PermanentFilter?.Expression)
                || !string.IsNullOrWhiteSpace(resource.PermanentFilter?.Expression);

    public async Task<bool> HasActiveRowLevelSecurityAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        if (_readSecurity is null)
        {
            return false;
        }

        return await _readSecurity
            .ResolveRowLevelSecurityFilterAsync(resource, cancellationToken)
            .ConfigureAwait(false) is not null;
    }

    public async Task EnsureReadableAsync(TemporalLayerSecurityTarget target, CancellationToken cancellationToken)
    {
        if (HasPermanentFilter(target.Snapshot, target.Resource, target.Publication))
        {
            throw new TemporalNotSupportedException(
                $"Layer '{target.Publication.Metadata.Name}' has a filter, and temporal history cannot be read or rolled back through a filtered layer.");
        }

        if (await HasActiveRowLevelSecurityAsync(target.Resource, cancellationToken).ConfigureAwait(false))
        {
            throw new TemporalNotSupportedException(
                $"Layer '{target.Publication.Metadata.Name}' has a row-level security filter, and temporal history cannot be read or rolled back through a filtered layer.");
        }
    }

    public async Task<ImmutableHashSet<string>> ResolveMaskedFieldsAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        if (_maskingPolicy is LayerReadSecurityTemporalMaskingPolicy)
        {
            return await _maskingPolicy
                .ResolveMaskedFieldsAsync(resource, cancellationToken)
                .ConfigureAwait(false) ?? ImmutableHashSet<string>.Empty;
        }

        var combined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await AddResolverMaskedFieldsAsync(combined, resource, cancellationToken).ConfigureAwait(false);
        await AddCustomPolicyMaskedFieldsAsync(combined, resource, cancellationToken).ConfigureAwait(false);
        return combined.Count == 0
            ? ImmutableHashSet<string>.Empty
            : combined.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task AddResolverMaskedFieldsAsync(
        HashSet<string> combined,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        if (_readSecurity is null)
        {
            AddHiddenSchemaAndAliasFields(combined, resource);
            return;
        }

        var resolved = await _readSecurity.ResolveMaskedFieldsAsync(resource, cancellationToken).ConfigureAwait(false);
        if (!resolved.IsDefaultOrEmpty)
        {
            combined.UnionWith(resolved);
        }
    }

    private async Task AddCustomPolicyMaskedFieldsAsync(
        HashSet<string> combined,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        if (_maskingPolicy is null)
        {
            return;
        }

        var policyFields = await _maskingPolicy.ResolveMaskedFieldsAsync(resource, cancellationToken).ConfigureAwait(false);
        if (policyFields is { Count: > 0 })
        {
            combined.UnionWith(policyFields);
        }
    }

    public async Task<bool> HasRollbackBlockingPoliciesAsync(
        TemporalLayerSecurityTarget target,
        CancellationToken cancellationToken)
        => await FindRollbackBlockingReasonAsync(target, cancellationToken).ConfigureAwait(false) is not null;

    public async Task EnsureRollbackAllowedAsync(
        TemporalLayerSecurityTarget target,
        CancellationToken cancellationToken)
    {
        if (await FindRollbackBlockingReasonAsync(target, cancellationToken).ConfigureAwait(false) is { } reason)
        {
            throw new TemporalNotSupportedException(reason);
        }
    }

    private async Task<string?> FindRollbackBlockingReasonAsync(
        TemporalLayerSecurityTarget target,
        CancellationToken cancellationToken)
    {
        if (HasPermanentFilter(target.Snapshot, target.Resource, target.Publication))
        {
            return $"Layer '{target.Publication.Metadata.Name}' has a filter, and temporal history cannot be read or rolled back through a filtered layer.";
        }

        if (await HasActiveRowLevelSecurityAsync(target.Resource, cancellationToken).ConfigureAwait(false)
            || await HasAnyScopedRowLevelSecurityPolicyAsync(target, cancellationToken).ConfigureAwait(false))
        {
            return $"Layer '{target.Publication.Metadata.Name}' has a row-level security filter, and temporal history cannot be read or rolled back through a filtered layer.";
        }

        if (await HasAnyFieldMaskAsync(target, cancellationToken).ConfigureAwait(false))
        {
            return $"Layer '{target.Publication.Metadata.Name}' has masked or hidden fields, and temporal rollback cannot safely restore masked columns.";
        }

        return null;
    }

    private async Task<bool> HasAnyFieldMaskAsync(
        TemporalLayerSecurityTarget target,
        CancellationToken cancellationToken)
    {
        var maskedFields = await ResolveMaskedFieldsAsync(target.Resource, cancellationToken).ConfigureAwait(false);
        if (!maskedFields.IsEmpty)
        {
            return true;
        }

        if (HasCustomMaskedSchemaField(target))
        {
            return true;
        }

        return await HasAnyScopedFieldMaskPolicyAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private bool HasCustomMaskedSchemaField(TemporalLayerSecurityTarget target)
    {
        if (_maskingPolicy is null || string.IsNullOrWhiteSpace(target.ServiceId))
        {
            return false;
        }

        foreach (var field in target.Resource.SchemaFields)
        {
            if (_maskingPolicy.IsFieldMasked(target.ServiceId, target.LayerId, field.Name)
                || (!string.IsNullOrWhiteSpace(field.SourceColumn)
                    && _maskingPolicy.IsFieldMasked(target.ServiceId, target.LayerId, field.SourceColumn)))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> HasAnyScopedRowLevelSecurityPolicyAsync(
        TemporalLayerSecurityTarget target,
        CancellationToken cancellationToken)
    {
        var layerName = target.Resource.Metadata.Name;
        if (_rlsPolicyStore is null || string.IsNullOrWhiteSpace(layerName))
        {
            return false;
        }

        var lookupServices = ResolveLookupServices(target);
        if (_rlsPolicyStore is ILayerRlsPolicyLookup layerLookup)
        {
            return await layerLookup
                .HasPoliciesForLayerAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
        }

        var allPolicies = await _rlsPolicyStore.ListPoliciesAsync(cancellationToken).ConfigureAwait(false);
        return allPolicies is { Count: > 0 }
            && allPolicies.Any(policy =>
                MatchesLayerScope(lookupServices, layerName, (policy.Service, policy.Layer))
                && ReadPolicyScopeRules.IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer));
    }

    private async Task<bool> HasAnyScopedFieldMaskPolicyAsync(
        TemporalLayerSecurityTarget target,
        CancellationToken cancellationToken)
    {
        var layerName = target.Resource.Metadata.Name;
        if (_fieldMaskPolicyStore is null || string.IsNullOrWhiteSpace(layerName))
        {
            return false;
        }

        var lookupServices = ResolveLookupServices(target);
        IReadOnlyList<FieldMaskPolicy> policies;
        if (_fieldMaskPolicyStore is ILayerFieldMaskPolicyLookup layerLookup)
        {
            policies = await layerLookup
                .GetPoliciesForLayerAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var allPolicies = await _fieldMaskPolicyStore.ListPoliciesAsync(cancellationToken).ConfigureAwait(false);
            policies = allPolicies is { Count: > 0 }
                ? allPolicies.Where(policy => MatchesLayerScope(lookupServices, layerName, (policy.Service, policy.Layer))).ToArray()
                : [];
        }

        return policies.Any(static policy =>
            !string.IsNullOrWhiteSpace(policy.Attribute)
            && ReadPolicyScopeRules.IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer));
    }

    private static HashSet<string> ResolveLookupServices(TemporalLayerSecurityTarget target)
    {
        var lookup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (target.Snapshot is not null
            && target.Snapshot.Index.ServiceNamesByResource.TryGetValue(target.Resource.Metadata.Id, out var names))
        {
            foreach (var name in names)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    lookup.Add(name);
                }
            }
        }

        if (target.Service is not null)
        {
            if (!string.IsNullOrWhiteSpace(target.Service.Metadata.Name))
            {
                lookup.Add(target.Service.Metadata.Name);
            }

            if (!string.IsNullOrWhiteSpace(target.Service.Metadata.Id))
            {
                lookup.Add(target.Service.Metadata.Id);
            }
        }

        if (lookup.Count == 0)
        {
            lookup.Add("*");
        }

        return lookup;
    }

    private static bool MatchesLayerScope(
        HashSet<string> lookupServices,
        string layerName,
        (string PolicyService, string PolicyLayer) policyScope)
        => (string.Equals(policyScope.PolicyService, "*", StringComparison.Ordinal)
            || lookupServices.Contains(policyScope.PolicyService))
           && (string.Equals(policyScope.PolicyLayer, "*", StringComparison.Ordinal)
               || string.Equals(policyScope.PolicyLayer, layerName, StringComparison.OrdinalIgnoreCase));

    private static void AddHiddenSchemaAndAliasFields(HashSet<string> target, MetadataV2Object resource)
    {
        foreach (var field in resource.HiddenSchemaFieldNames())
        {
            target.Add(field);
        }

        foreach (var field in resource.SchemaFields)
        {
            if (!string.IsNullOrWhiteSpace(field.SourceColumn) && target.Contains(field.Name))
            {
                target.Add(field.SourceColumn);
            }
        }
    }
}

internal readonly record struct TemporalLayerSecurityOptions
{
    public LayerReadSecurityResolver? ReadSecurity { get; init; }

    public IRlsPolicyStore? RlsPolicyStore { get; init; }

    public IFieldMaskPolicyStore? FieldMaskPolicyStore { get; init; }

    public ITemporalMaskingPolicy? MaskingPolicy { get; init; }
}

internal readonly record struct TemporalLayerSecurityTarget
{
    public MetadataV2GraphSnapshot? Snapshot { get; init; }

    public required MetadataV2Object Resource { get; init; }

    public required MetadataV2Layer Publication { get; init; }

    public MetadataV2Service? Service { get; init; }

    public string? ServiceId { get; init; }

    public int LayerId { get; init; }
}
