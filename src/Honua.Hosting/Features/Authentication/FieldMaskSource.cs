// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// Masking still applies when the caller requests the attribute. It is absent only when there is neither a request principal nor a job-security scope, and an empty policy set means no masking.
internal sealed partial class FieldMaskSource : IRegisteredLayerMaskSource
{
    private readonly IServiceProvider? _backgroundServices;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IFieldMaskPolicyStore _policyStore;
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly RbacOptions _rbacOptions;
    private readonly ILogger<FieldMaskSource> _logger;

    public FieldMaskSource(
        IHttpContextAccessor httpContextAccessor,
        IFieldMaskPolicyStore policyStore,
        IMetadataV2GraphProvider graphProvider,
        IOptions<RbacOptions> rbacOptions,
        ILogger<FieldMaskSource> logger,
        IServiceProvider? backgroundServices = null)
    {
        _backgroundServices = backgroundServices;
        _httpContextAccessor = httpContextAccessor;
        _policyStore = policyStore;
        _graphProvider = graphProvider;
        _rbacOptions = rbacOptions.Value;
        _logger = logger;
    }

    internal IFieldMaskPolicyStore PolicyStore => _policyStore;

    internal bool HasSameContext(
        IHttpContextAccessor accessor,
        IMetadataV2GraphProvider graphProvider,
        RbacOptions options,
        IServiceProvider? backgroundServices)
        => ReferenceEquals(_httpContextAccessor, accessor)
           && ReferenceEquals(_graphProvider, graphProvider)
           && ReferenceEquals(_rbacOptions, options)
           && ReferenceEquals(_backgroundServices, backgroundServices);

    public async Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var layerName = resource.Metadata.Name;
        if (string.IsNullOrWhiteSpace(layerName))
        {
            return ImmutableArray<string>.Empty;
        }

        var caller = ResolveCaller();
        var serviceNames = await ResolveServiceNamesAsync(resource, cancellationToken).ConfigureAwait(false);
        var lookupServices = RowLevelSecurityFilterSource.ResolveLookupServices(serviceNames);
        if (caller is null)
        {
            return await ResolvePrincipalLessMasksAsync(resource, lookupServices, cancellationToken)
                .ConfigureAwait(false);
        }

        var (principal, roles) = caller.Value;
        if (roles.Count == 0 && _policyStore is ILayerFieldMaskPolicyLookup layerLookup)
        {
            var policies = await layerLookup.GetPoliciesForLayerAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
            return ResolveRolelessMasks(resource, principal, policies);
        }

        return await ResolveRoleMasksAsync(
            resource,
            new RoleMaskLookup(principal, roles, lookupServices),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ImmutableArray<string>> ResolvePrincipalLessMasksAsync(
        MetadataV2Object resource,
        HashSet<string> lookupServices,
        CancellationToken cancellationToken)
    {
        // Principal-less background reads apply the union of scoped layer masks so masked fields
        // are never baked into shared caches or artifacts; policy-free layers remain unaffected.
        var layerPolicies = await GetLayerPoliciesAsync(lookupServices, resource.Metadata.Name, cancellationToken)
            .ConfigureAwait(false);
        var backgroundMasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddPolicyAttributes(backgroundMasks, layerPolicies.Where(static policy =>
            ReadPolicyScopeRules.IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer)));
        return ValidateMasks(resource, backgroundMasks);
    }

    private async Task<ImmutableArray<string>> ResolveRoleMasksAsync(
        MetadataV2Object resource,
        RoleMaskLookup lookup,
        CancellationToken cancellationToken)
    {
        var layerName = resource.Metadata.Name;
        if (_policyStore is IScopedFieldMaskAttributeLookup { CanReadScopedAttributes: true } scopedLookup)
        {
            var attributes = await scopedLookup
                .GetScopedAttributesAsync(new(lookup.Roles, lookup.Services, layerName), cancellationToken)
                .ConfigureAwait(false);
            if (SelectScopedAttributes(attributes, lookup) is { } selected)
            {
                return ValidateMasks(resource, selected);
            }
        }

        var maskedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasMatchedNamedRole = false;
        foreach (var service in lookup.Services)
        {
            var policies = await _policyStore.GetEffectivePoliciesAsync(lookup.Roles, service, layerName, cancellationToken)
                .ConfigureAwait(false);
            AddPolicyAttributes(maskedFields, policies);
            hasMatchedNamedRole |= ReadPolicyScopeRules.HasNamedRoleMatch(policies);
        }

        if (!hasMatchedNamedRole && !IsExemptFromUnmatchedFallback(lookup.Principal, lookup.Roles))
        {
            var fallback = await GetLayerPoliciesAsync(lookup.Services, layerName, cancellationToken)
                .ConfigureAwait(false);
            AddPolicyAttributes(maskedFields, fallback.Where(static policy =>
                ReadPolicyScopeRules.IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer)));
        }

        return ValidateMasks(resource, maskedFields);
    }

    private HashSet<string>? SelectScopedAttributes(
        IReadOnlyList<ScopedFieldMaskMatch> attributes,
        RoleMaskLookup lookup)
    {
        var hasMatchedNamedRole = attributes.Any(static attribute => attribute.MatchesNamedRole);
        var useFallback = !hasMatchedNamedRole && !IsExemptFromUnmatchedFallback(lookup.Principal, lookup.Roles);
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in attributes)
        {
            if ((!attribute.MatchesRole && !(useFallback && attribute.IsScopedLayerPolicy))
                || string.IsNullOrWhiteSpace(attribute.Attribute))
            {
                continue;
            }

            var name = attribute.Attribute.Trim();
            if (!fields.Add(name) && fields.TryGetValue(name, out var previous)
                && !string.Equals(name, previous, StringComparison.Ordinal))
            {
                // OData delta tokens hash field spelling. Consult the ordered policy lookups
                // to retain their first representative when multiple spellings match.
                return null;
            }
        }

        return fields;
    }

    private readonly record struct RoleMaskLookup(
        ClaimsPrincipal Principal,
        List<string> Roles,
        HashSet<string> Services);

    public async Task<RegisteredLayerMasks?> TryResolveRegisteredMasksAsync(
        MetadataV2Object resource,
        LayerRegistration registration,
        CancellationToken cancellationToken)
    {
        if (_policyStore is not IRegisteredLayerPolicyLookup lookup ||
            await TryGetRolelessScopeAsync(resource, registration.ConnectionId, cancellationToken).ConfigureAwait(false) is not { } scope)
        {
            return null;
        }

        var result = await lookup.TryGetRegisteredLayerPoliciesAsync(registration.Registry, scope.Query, cancellationToken)
            .ConfigureAwait(false);
        return result is null ? null
            : new RegisteredLayerMasks(ResolveRolelessMasks(resource, scope.Principal, result.Policies), result.Connection);
    }

    private async ValueTask<(ClaimsPrincipal Principal, RegisteredLayerQuery Query)?> TryGetRolelessScopeAsync(
        MetadataV2Object resource, string connectionId, CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext;
        var layer = resource.Metadata.Name;
        if (context is null || string.IsNullOrWhiteSpace(layer) ||
            RbacRoleClaims.Enumerate(context.User, _rbacOptions, context.RequestServices).Count != 0)
        {
            return null;
        }

        var principal = context.User;
        var services = await ResolveServiceNamesAsync(resource, cancellationToken).ConfigureAwait(false);
        return (principal, new RegisteredLayerQuery(connectionId,
            RowLevelSecurityFilterSource.ResolveLookupServices(services), layer));
    }

    internal sealed class CallerStyleLookup(
        FieldMaskSource masks, MetadataV2Object resource, IRegisteredStylePolicyLookup catalog) : IRegisteredLayerStyleLookup
    {
        internal MetadataV2Object? CallerResource { get; private set; }

        public async Task<RegisteredLayerStyle?> TryGetRegisteredLayerStyleAsync(
            LayerRegistration registration, int layerId, CancellationToken cancellationToken)
        {
            var scope = await masks.TryGetRolelessScopeAsync(resource, registration.ConnectionId, cancellationToken)
                .ConfigureAwait(false);
            if (scope is null)
            {
                return null;
            }

            var query = new RegisteredStylePolicyQuery(layerId, masks.PolicyStore, scope.Value.Query)
            {
                ApplyPolicies = rows => CallerResource = resource.WithSchemaFieldsHidden(
                    masks.ResolveRolelessMasks(resource, scope.Value.Principal, rows))
            };
            return await catalog.TryGetStyleWithPoliciesAsync(registration.Registry, query, cancellationToken).ConfigureAwait(false);
        }
    }

    private ImmutableArray<string> ResolveRolelessMasks(
        MetadataV2Object resource,
        ClaimsPrincipal principal,
        IReadOnlyList<FieldMaskPolicy> policies)
    {
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddPolicyAttributes(fields, policies.Where(static policy => ReadPolicyScopeRules.IsWildcardRole(policy.Role)));
        if (!IsFullAdmin(principal))
        {
            AddPolicyAttributes(fields, policies.Where(static policy =>
                ReadPolicyScopeRules.IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer)));
        }

        return ValidateMasks(resource, fields);
    }

    private ImmutableArray<string> ValidateMasks(MetadataV2Object resource, HashSet<string> maskedFields)
    {
        RefuseObjectIdMask(resource, maskedFields);
        return maskedFields.Count == 0 ? ImmutableArray<string>.Empty : maskedFields.ToImmutableArray();
    }

    // Saving such a policy is refused, so one can only predate that rule. Masking the identifier would
    // still have to name it in every layer description, so the layer is refused until the policy is fixed.
    internal void RefuseObjectIdMask(MetadataV2Object resource, HashSet<string> maskedFields)
    {
        var objectIdField = MetadataV2ObjectIdField.ResolveName(resource);
        if (maskedFields.Contains(objectIdField))
        {
            FieldMaskLog.ObjectIdMasked(_logger, resource.Metadata.Name, objectIdField);
            throw new ResourceAccessDeniedException();
        }
    }

    internal void RefuseObjectIdMask(MetadataV2Object resource, ImmutableArray<string> maskedFields)
    {
        if (maskedFields.IsDefaultOrEmpty)
        {
            return;
        }

        var objectIdField = MetadataV2ObjectIdField.ResolveName(resource);
        foreach (var field in maskedFields)
        {
            if (string.Equals(field, objectIdField, StringComparison.OrdinalIgnoreCase))
            {
                FieldMaskLog.ObjectIdMasked(_logger, resource.Metadata.Name, objectIdField);
                throw new ResourceAccessDeniedException();
            }
        }
    }

    private bool IsExemptFromUnmatchedFallback(ClaimsPrincipal principal, IReadOnlyList<string> roles)
        => IsFullAdmin(principal) || UnrestrictedReadRolePolicy.Matches(roles, _rbacOptions);

    private bool IsFullAdmin(ClaimsPrincipal principal)
        => ServiceDataEditorAuthorization.IsFullAdmin(
            principal,
            _rbacOptions,
            _httpContextAccessor.HttpContext?.RequestServices ?? _backgroundServices);

    private async Task<IEnumerable<FieldMaskPolicy>> GetLayerPoliciesAsync(
        HashSet<string> lookupServices,
        string layerName,
        CancellationToken cancellationToken)
    {
        if (_policyStore is ILayerFieldMaskPolicyLookup layerLookup)
        {
            return await layerLookup.GetPoliciesForLayerAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
        }

        var allPolicies = await _policyStore.ListPoliciesAsync(cancellationToken).ConfigureAwait(false);
        return allPolicies is null
            ? []
            : allPolicies.Where(policy =>
                RowLevelSecurityFilterSource.MatchesLayerScope(lookupServices, layerName, (policy.Service, policy.Layer)));
    }

    private static void AddPolicyAttributes(HashSet<string> target, IEnumerable<FieldMaskPolicy> policies)
    {
        foreach (var policy in policies)
        {
            if (!string.IsNullOrWhiteSpace(policy.Attribute))
            {
                target.Add(policy.Attribute.Trim());
            }
        }
    }

    private async Task<IReadOnlyCollection<string>> ResolveServiceNamesAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadPolicyServiceScope.ResolveAsync(resource,
                new(_httpContextAccessor.HttpContext, _graphProvider), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            FieldMaskLog.ServiceResolutionFailed(_logger, resource.Metadata.Name, ex);
            throw;
        }
    }

    private static partial class FieldMaskLog
    {
        [LoggerMessage(EventId = 4570, Level = LogLevel.Warning,
            Message = "Field-mask service-name resolution failed for layer '{Layer}'; policy resolution was refused")]
        public static partial void ServiceResolutionFailed(ILogger logger, string layer, Exception exception);

        [LoggerMessage(EventId = 4574, Level = LogLevel.Error,
            Message = "A field-mask policy masks '{Field}', the object ID field of layer '{Layer}'. Reads of the layer are refused for affected callers until the policy is deleted")]
        public static partial void ObjectIdMasked(ILogger logger, string layer, string field);
    }

    // A job with no submitter snapshot refuses the read rather than returning every attribute unmasked.
    private (ClaimsPrincipal Principal, List<string> Roles)? ResolveCaller()
    {
        // Background reads without a job security scope have no caller. Jobs with a missing submitter fail closed.
        var principal = ResolvePrincipal();
        if (principal is null)
        {
            return null;
        }

        var services = _httpContextAccessor.HttpContext?.RequestServices ?? _backgroundServices;
        return (principal, RbacRoleClaims.Enumerate(principal, _rbacOptions, services));
    }

    private ClaimsPrincipal? ResolvePrincipal()
    {
        var requestPrincipal = _httpContextAccessor.HttpContext?.User;
        if (requestPrincipal is not null)
        {
            return requestPrincipal;
        }

        var scope = JobSecurityScope.Current;
        if (scope is null)
        {
            return null;
        }

        if (scope.Submitter is null)
        {
            throw new UnauthorizedAccessException(
                "This job carries no submitter security context, so field masking cannot be enforced on its reads.");
        }

        return JobSecurityContextCapture.Restore(scope.Submitter);
    }
}
