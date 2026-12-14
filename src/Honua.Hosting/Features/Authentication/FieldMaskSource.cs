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

        var principal = ResolvePrincipal();
        if (principal is null)
        {
            // No request context and no job-security scope (e.g. tile seeding, an import
            // worker, a scheduler) — there is no caller whose masks could apply. Geoprocessing
            // reads never land here: JobSecurityScope is active for the whole job dispatch, so
            // they either resolve the submitter or fail closed below.
            return ImmutableArray<string>.Empty;
        }

        var roles = RbacRoleClaims.Enumerate(
            principal,
            _rbacOptions,
            _httpContextAccessor.HttpContext?.RequestServices ?? _backgroundServices);

        var layerName = resource.Metadata.Name;
        if (string.IsNullOrWhiteSpace(layerName))
        {
            return ImmutableArray<string>.Empty;
        }

        var serviceNames = await ResolveServiceNamesAsync(resource, cancellationToken).ConfigureAwait(false);
        var lookupServices = RowLevelSecurityFilterSource.ResolveLookupServices(serviceNames);
        if (roles.Count == 0 && _policyStore is ILayerFieldMaskPolicyLookup layerLookup)
        {
            var policies = await layerLookup.GetPoliciesForLayerAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
            return ResolveRolelessMasks(resource, principal, policies);
        }

        var maskedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in lookupServices)
        {
            var policies = await _policyStore.GetEffectivePoliciesAsync(roles, service, layerName, cancellationToken)
                .ConfigureAwait(false);
            AddPolicyAttributes(maskedFields, policies);
        }

        if (maskedFields.Count == 0 && !IsFullAdmin(principal))
        {
            var fallback = await GetLayerPoliciesAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
            AddPolicyAttributes(maskedFields, fallback);
        }

        return ValidateMasks(resource, maskedFields);
    }

    public async Task<RegisteredLayerMasks?> TryResolveRegisteredMasksAsync(
        MetadataV2Object resource,
        LayerRegistration registration,
        CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext;
        var layer = resource.Metadata.Name;
        if (_policyStore is not IRegisteredLayerPolicyLookup lookup || context is null ||
            string.IsNullOrWhiteSpace(layer) ||
            RbacRoleClaims.Enumerate(context.User, _rbacOptions, context.RequestServices).Count != 0)
        {
            return null;
        }

        var principal = context.User;
        var services = await ResolveServiceNamesAsync(resource, cancellationToken).ConfigureAwait(false);
        var query = new RegisteredLayerQuery(registration.ConnectionId,
            RowLevelSecurityFilterSource.ResolveLookupServices(services), layer);
        var result = await lookup.TryGetRegisteredLayerPoliciesAsync(registration.Registry, query, cancellationToken)
            .ConfigureAwait(false);
        return result is null ? null
            : new RegisteredLayerMasks(ResolveRolelessMasks(resource, principal, result.Policies), result.Connection);
    }

    private ImmutableArray<string> ResolveRolelessMasks(
        MetadataV2Object resource,
        ClaimsPrincipal principal,
        IReadOnlyList<FieldMaskPolicy> policies)
    {
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddPolicyAttributes(fields, policies.Where(static policy => policy.Role == "*"));
        if (fields.Count == 0 && !IsFullAdmin(principal))
        {
            AddPolicyAttributes(fields, policies);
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
