// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.FeatureStore.Services;

public sealed class LayerReadSecurityResolver
{
    private readonly IMetadataV2GraphProvider? _v2Provider;
    private readonly IFilterExpressionService? _filterExpressionService;
    private readonly IRowLevelSecurityFilterSource? _rlsFilterSource;
    private readonly IFieldMaskSource? _fieldMaskSource;

    public LayerReadSecurityResolver(
        IMetadataV2GraphProvider? v2Provider,
        IFilterExpressionService? filterExpressionService,
        IRowLevelSecurityFilterSource? rlsFilterSource,
        IFieldMaskSource? fieldMaskSource)
    {
        _v2Provider = v2Provider;
        _filterExpressionService = filterExpressionService;
        _rlsFilterSource = rlsFilterSource;
        _fieldMaskSource = fieldMaskSource;
    }

    public static LayerReadSecurityResolver FromServices(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return new LayerReadSecurityResolver(
            services.GetService<IMetadataV2GraphProvider>(),
            services.GetService<IFilterExpressionService>(),
            services.GetService<IRowLevelSecurityFilterSource>(),
            services.GetService<IFieldMaskSource>());
    }

    [RequiresPublishedLayerScope]
    public async Task<FeatureQuery> ApplyAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var resource = await FindResourceAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (resource is not null)
        {
            return await ApplyAsync(resource, query, cancellationToken).ConfigureAwait(false);
        }

        // A caller's read of a layer the metadata index does not know (for example one removed after the
        // endpoint resolved it) has no policy to apply, so it is refused rather than read unrestricted.
        // Server-internal reads outside any caller keep reading unbound tables.
        if (_v2Provider is not null && _rlsFilterSource?.IsCallerRead == true)
        {
            throw new ResourceAccessDeniedException();
        }

        FeatureQuerySecurity.Validate(query);
        return query;
    }

    [RequiresPublishedLayerScope]
    public async Task<FeatureQuery> ApplyAsync(
        MetadataV2Object resource,
        FeatureQuery query,
        CancellationToken cancellationToken)
        => await ApplyAsync(
            await ResolveTargetAsync(resource, cancellationToken).ConfigureAwait(false),
            query,
            cancellationToken).ConfigureAwait(false);

    [RequiresPublishedLayerScope]
    public Task<LayerReadSecurityTarget> ResolveTargetAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
        => _rlsFilterSource?.FindValidatedSnapshot(resource) is { } validated
            ? Task.FromResult(LayerReadSecurityTarget.Resolve(validated, resource))
            : LayerReadSecurityTarget.ResolveAsync(_v2Provider, resource, cancellationToken);

    public async Task<FeatureQuery> ApplyAsync(
        LayerReadSecurityTarget target,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var resource = target.Resource;
        ArgumentNullException.ThrowIfNull(resource);
        target.ValidateOwnership();

        if (CanResolveCombined(query))
        {
            var permanentFilter = PermanentFilterResolver.Resolve(target, _filterExpressionService);
            var combined = await ((ICombinedReadSecuritySource)_rlsFilterSource!)
                .ResolveCombinedAsync(resource, _fieldMaskSource!, cancellationToken)
                .ConfigureAwait(false);
            var filter = SqlFragmentHelpers.CombineSqlFilters(permanentFilter, combined.RowFilter);
            if (filter is not null)
            {
                query = query with { EnforcedSqlFilter = filter };
            }

            var combinedMaskedFields = UnionHiddenSchemaFields(resource, combined.MaskedFields, query.PublicIdAttributeName);
            if (!combinedMaskedFields.IsDefaultOrEmpty)
            {
                query = query with { EnforcedMaskedFields = combinedMaskedFields };
            }

            FeatureQuerySecurity.Validate(query);
            return query;
        }

        if (query.EnforcedSqlFilter is null)
        {
            var enforcedFilter = await ResolveEnforcedSqlFilterAsync(target, cancellationToken).ConfigureAwait(false);
            if (enforcedFilter is not null)
            {
                query = query with { EnforcedSqlFilter = enforcedFilter };
            }
        }

        var maskedFields = query.EnforcedMaskedFields is { } existingMaskedFields
            ? MergeHiddenSchemaFields(resource, existingMaskedFields, query.PublicIdAttributeName)
            : await ResolveQueryMaskedFieldsAsync(resource, query.PublicIdAttributeName, cancellationToken).ConfigureAwait(false);
        if (!maskedFields.IsDefaultOrEmpty)
        {
            query = query with { EnforcedMaskedFields = maskedFields };
        }

        FeatureQuerySecurity.Validate(query);
        return query;
    }

    public async Task<ImmutableArray<string>> ResolveMaskedFieldsAsync(int layerId, CancellationToken cancellationToken)
    {
        var resource = await FindResourceAsync(layerId, cancellationToken).ConfigureAwait(false);
        return resource is null
            ? ImmutableArray<string>.Empty
            : await ResolveMaskedFieldsAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    [RequiresPublishedLayerScope]
    public async Task<SqlFragment?> ResolveEnforcedSqlFilterAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var resource = await FindResourceAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (resource is not null)
        {
            return await ResolveEnforcedSqlFilterAsync(resource, cancellationToken).ConfigureAwait(false);
        }

        if (_v2Provider is not null && _rlsFilterSource?.IsCallerRead == true)
        {
            throw new ResourceAccessDeniedException();
        }

        return null;
    }

    public async Task<SqlFragment?> ResolveEnforcedSqlFilterForOnlyLayerAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var snapshot = _v2Provider is null
            ? null
            : await _v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        using var layerScope = LayerDefinitionFilterScope.PushOnlyLayerOf(snapshot, layerId);
        return await ResolveEnforcedSqlFilterAsync(layerId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SqlFragment?> ResolveRowLevelSecurityFilterAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var resource = await FindResourceAsync(layerId, cancellationToken).ConfigureAwait(false);
        return resource is null
            ? null
            : await ResolveRowLevelSecurityFilterAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    public Task<SqlFragment?> ResolveRowLevelSecurityFilterAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return _rlsFilterSource is null
            ? Task.FromResult<SqlFragment?>(null)
            : _rlsFilterSource.ResolveAsync(resource, cancellationToken);
    }

    // The rows of a resource left to this caller before any published layer narrows them.
    public Task<SqlFragment?> ResolveResourceFilterAsync(MetadataV2Object resource, CancellationToken cancellationToken)
        => ResolveEnforcedSqlFilterAsync(new LayerReadSecurityTarget(resource), cancellationToken);

    [RequiresPublishedLayerScope]
    public async Task EnsureNoUnenforcedPolicyAsync(
        string providerDisplayName,
        int layerId,
        MetadataV2Object? boundResource,
        bool rejectPermanentFilter,
        CancellationToken cancellationToken)
    {
        var resource = boundResource ?? await FindResourceAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (resource is null)
        {
            if (_v2Provider is not null && _rlsFilterSource?.IsCallerRead == true)
            {
                throw new ResourceAccessDeniedException();
            }

            return;
        }

        if (rejectPermanentFilter
            && (await ResolveTargetAsync(resource, cancellationToken).ConfigureAwait(false)).PermanentFilters().Any())
        {
            throw new NotSupportedException(
                $"Layer {layerId} has a permanent (row-visibility) filter configured, but the {providerDisplayName} provider cannot enforce it: " +
                "permanent filters are not translated for this provider. " +
                "Configure permanent filters only on providers that apply them, or remove the permanent filter from this layer.");
        }

        if (_rlsFilterSource is not null)
        {
            var rlsFilter = await _rlsFilterSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
            if (rlsFilter is not null)
            {
                throw new NotSupportedException(
                    $"Layer {layerId} has a row-level security policy that applies to this request, but the {providerDisplayName} provider cannot enforce it: " +
                    "row-level security predicates are only applied by the Postgres provider. " +
                    "Configure row-level security policies only on Postgres layers, or remove the policy that targets this layer.");
            }
        }

        if (resource.HiddenSchemaFieldNames().Count > 0)
        {
            throw new NotSupportedException(
                $"Layer {layerId} has hidden schema fields configured, but the {providerDisplayName} provider cannot enforce them: " +
                "hidden schema field masks are only applied by the Postgres provider. " +
                "Expose all schema fields on this provider, or move the layer to Postgres.");
        }

        var maskedFields = await ResolvePolicyMaskedFieldsAsync(resource, cancellationToken).ConfigureAwait(false);
        if (!maskedFields.IsDefaultOrEmpty)
        {
            throw new NotSupportedException(
                $"Layer {layerId} has a field-mask policy that applies to this request, but the {providerDisplayName} provider cannot enforce it: " +
                "field masks are only applied by the Postgres provider. " +
                "Configure field-mask policies only on Postgres layers, or remove the policy that targets this layer.");
        }
    }

    private bool CanResolveCombined(FeatureQuery query)
        => query.EnforcedSqlFilter is null
           && query.EnforcedMaskedFields is null
           && _rlsFilterSource is ICombinedReadSecuritySource combined
           && _fieldMaskSource is not null
           && combined.CanResolveWith(_fieldMaskSource);

    public Task<ImmutableArray<string>> ResolveMaskedFieldsAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return ResolveQueryMaskedFieldsAsync(resource, publicIdAttributeName: null, cancellationToken);
    }

    private async Task<ImmutableArray<string>> ResolveQueryMaskedFieldsAsync(
        MetadataV2Object resource,
        string? publicIdAttributeName,
        CancellationToken cancellationToken)
    {
        var policyMasks = await ResolvePolicyMaskedFieldsAsync(resource, cancellationToken).ConfigureAwait(false);
        return UnionHiddenSchemaFields(resource, policyMasks, publicIdAttributeName);
    }

    private async Task<ImmutableArray<string>> ResolvePolicyMaskedFieldsAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        return _fieldMaskSource is null
            ? ImmutableArray<string>.Empty
            : await _fieldMaskSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    // Caller-supplied EnforcedMaskedFields may intentionally mask only a specific logical alias
    // (for example when another visible field shares the physical column name), so merge hidden
    // schema fields and their source columns without re-expanding caller-supplied masks.
    private static ImmutableArray<string> MergeHiddenSchemaFields(
        MetadataV2Object resource,
        ImmutableArray<string> existingMasks,
        string? publicIdAttributeName)
    {
        var hiddenMasks = UnionHiddenSchemaFields(resource, ImmutableArray<string>.Empty, publicIdAttributeName);
        if (hiddenMasks.IsDefaultOrEmpty)
        {
            return existingMasks;
        }

        if (existingMasks.IsDefaultOrEmpty)
        {
            return hiddenMasks;
        }

        var combined = new HashSet<string>(existingMasks, StringComparer.OrdinalIgnoreCase);
        combined.UnionWith(hiddenMasks);
        return combined.ToImmutableArray();
    }

    public static ImmutableArray<string> UnionHiddenSchemaFields(
        MetadataV2Object resource,
        ImmutableArray<string> policyMasks,
        string? publicIdAttributeName = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var hidden = resource.HiddenSchemaFieldNames();
        var hasPolicyMasks = !policyMasks.IsDefaultOrEmpty;
        if (hidden.Count == 0 && !hasPolicyMasks)
        {
            return ImmutableArray<string>.Empty;
        }

        var combined = new HashSet<string>(
            hasPolicyMasks ? policyMasks : [],
            StringComparer.OrdinalIgnoreCase);
        foreach (var field in hidden)
        {
            if (string.IsNullOrWhiteSpace(publicIdAttributeName) ||
                !string.Equals(field, publicIdAttributeName, StringComparison.OrdinalIgnoreCase))
            {
                combined.Add(field);
            }
        }

        AddSchemaColumnAliases(resource, combined, publicIdAttributeName);
        return combined.Count == 0 ? ImmutableArray<string>.Empty : combined.ToImmutableArray();
    }

    // Storage-mapped relational readers also resolve fields by physical SourceColumn when no
    // published field owns that name, so any masked or hidden logical field withholds its
    // unshadowed physical column alias without blocking a visible published field of the same
    // name, and a policy targeting an unshadowed physical column withholds its logical field.
    private static void AddSchemaColumnAliases(
        MetadataV2Object resource,
        HashSet<string> maskedFields,
        string? publicIdAttributeName)
    {
        var publishedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            publishedNames.Add(field.Name);
        }

        foreach (var field in resource.SchemaFields)
        {
            if (string.IsNullOrWhiteSpace(field.SourceColumn)
                || publishedNames.Contains(field.SourceColumn))
            {
                continue;
            }

            if (maskedFields.Contains(field.Name)
                && !string.Equals(field.SourceColumn, publicIdAttributeName, StringComparison.OrdinalIgnoreCase))
            {
                maskedFields.Add(field.SourceColumn);
            }
            else if (maskedFields.Contains(field.SourceColumn)
                && (string.IsNullOrWhiteSpace(publicIdAttributeName)
                    || !string.Equals(field.Name, publicIdAttributeName, StringComparison.OrdinalIgnoreCase)))
            {
                maskedFields.Add(field.Name);
            }
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<SqlFragment?> ResolveEnforcedSqlFilterAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
        => await ResolveEnforcedSqlFilterAsync(
            await ResolveTargetAsync(resource, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);

    private async Task<SqlFragment?> ResolveEnforcedSqlFilterAsync(
        LayerReadSecurityTarget target,
        CancellationToken cancellationToken)
    {
        var permanentFilter = PermanentFilterResolver.Resolve(target, _filterExpressionService);

        // The RLS source returns null when no policy applies (or there is no request
        // context) and fails secure itself when a policy cannot be translated.
        var rlsFilter = _rlsFilterSource is null
            ? null
            : await _rlsFilterSource.ResolveAsync(target.Resource, cancellationToken).ConfigureAwait(false);

        // The shared helper shifts the right-hand fragment's @pN / $N placeholders past the
        // permanent filter's parameters so the merged parameter list lines up positionally.
        return SqlFragmentHelpers.CombineSqlFilters(permanentFilter, rlsFilter);
    }

    public static SqlFragment? ResolvePermanentFilter(
        MetadataV2Object resource,
        IFilterExpressionService? filterExpressionService)
        => PermanentFilterResolver.Resolve(resource, filterExpressionService);

    public static SqlFragment? ResolvePermanentFilter(
        LayerReadSecurityTarget target,
        IFilterExpressionService? filterExpressionService)
        => PermanentFilterResolver.Resolve(target, filterExpressionService);

    public static FilterExpression? RequirePermanentFilterExpression(
        MetadataV2Object resource,
        IFilterExpressionService? filterExpressionService)
        => PermanentFilterResolver.ParseSavedExpression(resource, filterExpressionService);

    public static FilterExpression? RequirePermanentFilterExpression(
        LayerReadSecurityTarget target,
        IFilterExpressionService? filterExpressionService)
        => PermanentFilterResolver.ParseSavedExpression(target, filterExpressionService);

    public Task<MetadataV2Object?> ResolveResourceAsync(int layerId, CancellationToken cancellationToken)
        => FindResourceAsync(layerId, cancellationToken);

    private async Task<MetadataV2Object?> FindResourceAsync(int layerId, CancellationToken cancellationToken)
    {
        if (_v2Provider is null)
        {
            return null;
        }

        var snapshot = await _v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var candidates = FindResourceCandidates(snapshot, layerId);
        if (candidates.Length > 1)
        {
            await RejectAmbiguousPolicyAsync(snapshot, candidates, cancellationToken).ConfigureAwait(false);
        }
        return candidates.FirstOrDefault();
    }

    private static MetadataV2Object[] FindResourceCandidates(MetadataV2GraphSnapshot snapshot, int layerId)
    {
        var boundResources = snapshot.Graph.StorageBindings
            .Where(binding => binding.StorageLayerId == layerId)
            .Select(binding => snapshot.Index.ResourcesById.GetValueOrDefault(binding.ResourceId))
            .OfType<MetadataV2Object>();
        var publishedResources = snapshot.Graph.Publications
            .Select(publication => (Publication: publication, Resource: snapshot.ResolveResource(publication)))
            .Where(candidate => candidate.Resource is not null &&
                snapshot.ResolveStorageLayerId(candidate.Publication, candidate.Resource) == layerId)
            .Select(candidate => candidate.Resource!);
        var candidates = boundResources.Concat(publishedResources)
            .DistinctBy(candidate => candidate.Metadata.Id, StringComparer.Ordinal)
            .ToArray();
        var featureResources = candidates.Where(IsFeatureResource).ToArray();
        if (featureResources.Length == 0 || featureResources.Length == candidates.Length)
        {
            return candidates;
        }

        var bindings = snapshot.Graph.StorageBindings.Where(binding => binding.StorageLayerId == layerId)
            .ToLookup(binding => binding.ResourceId, StringComparer.Ordinal);
        if (featureResources.Any(resource =>
            !bindings[resource.Metadata.Id].Any() || bindings[resource.Metadata.Id]
                .Any(binding => binding.StorageType is not (MetadataV2StorageType.RelationalTable
                    or MetadataV2StorageType.SqlView
                    or MetadataV2StorageType.SqlQuery))))
        {
            return candidates;
        }

        // Numeric handles cannot distinguish schemas or connection aliases; matching table names remain ambiguous.
        var featureTableNames = featureResources.SelectMany(resource => bindings[resource.Metadata.Id]
                .Select(binding => FeatureStorageMapping.FromMetadata(resource, binding).TableName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return candidates.Where(resource => IsFeatureResource(resource) || !UsesDistinctTables(resource)).ToArray();

        bool UsesDistinctTables(MetadataV2Object resource)
        {
            var resourceBindings = bindings[resource.Metadata.Id].ToArray();
            try
            {
                return resourceBindings.Length > 0 && resourceBindings.All(binding =>
                    binding.StorageType is (MetadataV2StorageType.RelationalTable
                        or MetadataV2StorageType.SqlView
                        or MetadataV2StorageType.SqlQuery) &&
                    !featureTableNames.Contains(FeatureStorageMapping.FromMetadata(resource, binding).TableName));
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    private static bool IsFeatureResource(MetadataV2Object resource)
        => resource.Type is MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table;

    private async Task RejectAmbiguousPolicyAsync(
        MetadataV2GraphSnapshot snapshot,
        IReadOnlyList<MetadataV2Object> resources,
        CancellationToken cancellationToken)
    {
        foreach (var resource in resources)
        {
            var hasLayerFilter = snapshot.Graph.Publications.Any(publication =>
                string.Equals(publication.ResourceId, resource.Metadata.Id, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(publication.PermanentFilter?.Expression));
            if (hasLayerFilter ||
                !string.IsNullOrWhiteSpace(resource.PermanentFilter?.Expression) ||
                (_rlsFilterSource is not null && await _rlsFilterSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false) is not null) ||
                !(await ResolveMaskedFieldsAsync(resource, cancellationToken).ConfigureAwait(false)).IsDefaultOrEmpty)
            {
                throw new ResourceAccessDeniedException();
            }
        }
    }

}
