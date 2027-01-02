// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Authorization.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// Claim values are bound as parameters so the predicate cannot inject SQL, and a matching policy with no claim value becomes false rather than showing every row.
internal sealed partial class RowLevelSecurityFilterSource : IRowLevelSecurityFilterSource, ICombinedReadSecuritySource
{
    private readonly IServiceProvider? _backgroundServices;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IRlsPolicyStore _policyStore;
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IFilterExpressionService _filterExpressionService;
    private readonly RbacOptions _rbacOptions;
    private readonly ILogger<RowLevelSecurityFilterSource> _logger;

    public RowLevelSecurityFilterSource(
        IHttpContextAccessor httpContextAccessor,
        IRlsPolicyStore policyStore,
        IMetadataV2GraphProvider graphProvider,
        IFilterExpressionService filterExpressionService,
        IOptions<RbacOptions> rbacOptions,
        ILogger<RowLevelSecurityFilterSource> logger,
        IServiceProvider? backgroundServices = null)
    {
        _backgroundServices = backgroundServices;
        _httpContextAccessor = httpContextAccessor;
        _policyStore = policyStore;
        _graphProvider = graphProvider;
        _filterExpressionService = filterExpressionService;
        _rbacOptions = rbacOptions.Value;
        _logger = logger;
    }

    public bool IsCallerRead => _httpContextAccessor.HttpContext is not null;

    public MetadataV2GraphSnapshot? FindValidatedSnapshot(MetadataV2Object resource)
        => ValidatedMetadataSnapshot.Find(_httpContextAccessor.HttpContext, resource);

    public async Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
    {
        var predicates = await ResolvePredicatesAsync(resource, cancellationToken).ConfigureAwait(false);
        SqlFragment? combined = null;
        foreach (var (_, predicate) in predicates)
        {
            combined = combined is null ? predicate : AndFragments(combined, predicate);
        }

        return combined;
    }

    public async Task<IReadOnlyList<FilterExpression>> ResolveExpressionsAsync(
        MetadataV2Object resource, CancellationToken cancellationToken = default)
        => (await ResolvePredicatesAsync(resource, cancellationToken).ConfigureAwait(false))
            .Select(static predicate => predicate.Expression).ToArray();

    private async Task<IReadOnlyList<(FilterExpression Expression, SqlFragment Sql)>> ResolvePredicatesAsync(
        MetadataV2Object resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var layerName = resource.Metadata.Name;
        if (string.IsNullOrWhiteSpace(layerName))
        {
            return [];
        }

        var principal = ResolvePrincipal();
        var serviceNames = await ResolveServiceNamesAsync(resource, cancellationToken).ConfigureAwait(false);
        if (principal is null)
        {
            // Background reads with no caller principal still proceed on policy-free layers,
            // but fail closed when the layer carries RLS policies.
            return await HasAnyLayerPolicyAsync(serviceNames, layerName, cancellationToken).ConfigureAwait(false)
                ? [BuildFailClosedPredicate()]
                : [];
        }

        return await ResolvePrincipalPredicatesAsync(
            new PrincipalPredicateContext(resource, principal, serviceNames),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<(FilterExpression Expression, SqlFragment Sql)>> ResolvePrincipalPredicatesAsync(
        PrincipalPredicateContext context,
        CancellationToken cancellationToken)
    {
        var layerName = context.Resource.Metadata.Name;
        var roles = ResolveRoles(context.Principal);
        var policies = await CollectPoliciesAsync(roles, context.ServiceNames, layerName, cancellationToken).ConfigureAwait(false);
        var exempt = IsExemptFromUnmatchedFallback(context.Principal, roles);
        if (policies.Count == 0)
        {
            return !exempt && await HasAnyLayerPolicyAsync(context.ServiceNames, layerName, cancellationToken).ConfigureAwait(false)
                ? [BuildFailClosedPredicate()]
                : [];
        }

        // A role='*' policy must not disable fail-closed enforcement when named-role policies also protect the layer.
        if (!exempt
            && !ReadPolicyScopeRules.HasNamedRoleMatch(policies)
            && await HasScopedNamedRoleLayerPolicyAsync(context.ServiceNames, layerName, cancellationToken).ConfigureAwait(false))
        {
            return [BuildFailClosedPredicate()];
        }

        return policies.Select(policy => BuildPredicate(policy, context.Principal, context.Resource)).ToArray();
    }

    private List<string> ResolveRoles(ClaimsPrincipal? principal)
        => principal is null
            ? []
            : RbacRoleClaims.Enumerate(
                principal,
                _rbacOptions,
                _httpContextAccessor.HttpContext?.RequestServices ?? _backgroundServices);

    private readonly record struct PrincipalPredicateContext(
        MetadataV2Object Resource,
        ClaimsPrincipal Principal,
        IReadOnlyCollection<string> ServiceNames);

    private bool IsExemptFromUnmatchedFallback(ClaimsPrincipal principal, IReadOnlyList<string> roles)
        => IsFullAdmin(principal) || UnrestrictedReadRolePolicy.Matches(roles, _rbacOptions);

    private bool IsFullAdmin(ClaimsPrincipal principal)
        => ServiceDataEditorAuthorization.IsFullAdmin(
            principal,
            _rbacOptions,
            _httpContextAccessor.HttpContext?.RequestServices ?? _backgroundServices);

    private async Task<bool> HasAnyLayerPolicyAsync(
        IReadOnlyCollection<string> serviceNames,
        string layerName,
        CancellationToken cancellationToken)
    {
        var lookupServices = ResolveLookupServices(serviceNames);
        if (_policyStore is ILayerRlsPolicyLookup layerLookup)
        {
            return await layerLookup
                .HasPoliciesForLayerAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
        }

        var allPolicies = await _policyStore.ListPoliciesAsync(cancellationToken).ConfigureAwait(false);
        return allPolicies is { Count: > 0 } &&
               allPolicies.Any(policy =>
                   MatchesLayerScope(lookupServices, layerName, (policy.Service, policy.Layer))
                   && ReadPolicyScopeRules.IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer));
    }

    private async Task<bool> HasScopedNamedRoleLayerPolicyAsync(
        IReadOnlyCollection<string> serviceNames,
        string layerName,
        CancellationToken cancellationToken)
    {
        var lookupServices = ResolveLookupServices(serviceNames);
        if (_policyStore is ILayerRlsPolicyLookup layerLookup)
        {
            return await layerLookup
                .HasScopedNamedRolePoliciesForLayerAsync(lookupServices, layerName, cancellationToken)
                .ConfigureAwait(false);
        }

        var allPolicies = await _policyStore.ListPoliciesAsync(cancellationToken).ConfigureAwait(false);
        return allPolicies is { Count: > 0 } &&
               allPolicies.Any(policy =>
                   MatchesLayerScope(lookupServices, layerName, (policy.Service, policy.Layer))
                   && ReadPolicyScopeRules.IsScopedNamedRolePolicy(policy.Role, policy.Service, policy.Layer));
    }

    internal static HashSet<string> ResolveLookupServices(IReadOnlyCollection<string> serviceNames)
    {
        // Every concrete-service lookup already includes wildcard-service policies.
        // A separate wildcard lookup is only needed without a resolvable publication.
        var lookupServices = new HashSet<string>(serviceNames, StringComparer.OrdinalIgnoreCase);
        if (lookupServices.Count == 0)
        {
            lookupServices.Add("*");
        }

        return lookupServices;
    }

    internal static bool MatchesLayerScope(
        HashSet<string> lookupServices,
        string layerName,
        (string PolicyService, string PolicyLayer) policyScope)
        => (string.Equals(policyScope.PolicyService, "*", StringComparison.Ordinal) ||
            lookupServices.Contains(policyScope.PolicyService))
           && (string.Equals(policyScope.PolicyLayer, "*", StringComparison.Ordinal) ||
               string.Equals(policyScope.PolicyLayer, layerName, StringComparison.OrdinalIgnoreCase));

    private static (FilterExpression Expression, SqlFragment Sql) BuildFailClosedPredicate()
    {
        var expression = new BinaryExpression(
            new Literal(1, LiteralType.Number),
            BinaryOperator.In,
            new ValueList(Array.Empty<FilterExpression>()));
        return (expression, new SqlFragment("FALSE", Array.Empty<object?>()));
    }

    private async Task<IReadOnlyList<RlsPolicy>> CollectPoliciesAsync(
        IReadOnlyList<string> roles,
        IReadOnlyCollection<string> serviceNames,
        string layerName,
        CancellationToken cancellationToken)
    {
        // De-duplicate across services by policy id; the same "*"-service policy
        // would otherwise be returned once per candidate service.
        var byId = new Dictionary<Guid, RlsPolicy>();
        var lookupServices = ResolveLookupServices(serviceNames);

        foreach (var service in lookupServices)
        {
            var policies = await _policyStore
                .GetEffectivePoliciesAsync(roles, service, layerName, cancellationToken)
                .ConfigureAwait(false);
            foreach (var policy in policies)
            {
                byId[policy.PolicyId] = policy;
            }
        }

        return byId.Values.ToList();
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
            RlsLog.ServiceResolutionFailed(_logger, resource.Metadata.Name, ex);
            throw;
        }
    }

    private (FilterExpression Expression, SqlFragment Sql) BuildPredicate(RlsPolicy policy, ClaimsPrincipal principal, MetadataV2Object resource)
    {
        try
        {
            return TranslatePolicy(policy, principal, resource);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidReadPolicyRestrictionException(exception);
        }
        catch (Exception exception) when (exception is not IUnenforceableReadPolicyFailure and not OutOfMemoryException)
        {
            throw new UntranslatableReadPolicyException(exception.Message, exception);
        }
    }

    private (FilterExpression Expression, SqlFragment Sql) TranslatePolicy(RlsPolicy policy, ClaimsPrincipal principal, MetadataV2Object resource)
    {
        var values = principal
            .FindAll(policy.ClaimType)
            .Select(static claim => claim.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var attribute = resource.SchemaFields.FirstOrDefault(field =>
            string.Equals(field.Name, policy.Attribute, StringComparison.OrdinalIgnoreCase))?.Name ?? policy.Attribute;
        FilterExpression expression = BuildExpression(policy, values, attribute);
        var restriction = RlsPolicyRestrictions.Parse(
            _filterExpressionService, policy.FilterExpression, policy.AreaGeometry,
            resource.FindPrimaryGeometryField()?.Name);
        if (restriction is not null)
        {
            expression = new BinaryExpression(expression, BinaryOperator.And, restriction);
        }

        var normalized = _filterExpressionService.Normalize(expression, resource);
        var translation = _filterExpressionService.Translate(normalized, resource);
        if (!translation.IsSuccess || translation.IsUnknownField || translation.SqlFilter is null)
        {
            // A configured policy that cannot translate (e.g. attribute not in the
            // schema) must never be silently dropped — that would leak hidden rows.
            throw new UntranslatableReadPolicyException(
                $"RLS policy '{policy.PolicyId}' for layer '{resource.Metadata.Name}' could not be translated: {translation.ErrorMessage ?? "unknown error"}.");
        }

        return (normalized, translation.SqlFilter);
    }

    private static BinaryExpression BuildExpression(RlsPolicy policy, List<string> values, string attribute)
    {
        var property = new PropertyReference(attribute);

        if (values.Count == 0)
        {
            // No claim value -> deny all rows. An empty IN list translates to FALSE
            // in every provider, which is the fail-secure outcome we want.
            return new BinaryExpression(property, BinaryOperator.In, new ValueList(Array.Empty<FilterExpression>()));
        }

        if (policy.Comparison == RlsComparison.Equals)
        {
            return new BinaryExpression(property, BinaryOperator.Equal, ToLiteral(values[0]));
        }

        var literals = values.Select(ToLiteral).Cast<FilterExpression>().ToList();
        return new BinaryExpression(property, BinaryOperator.In, new ValueList(literals));
    }

    private static Literal ToLiteral(string value) => new(value, LiteralType.Text);

    private static SqlFragment AndFragments(SqlFragment left, SqlFragment right)
    {
        var offset = left.Parameters.Count;
        var rightSql = ShiftParameterPlaceholders(right.Sql, offset);
        var parameters = new List<object?>(left.Parameters);
        parameters.AddRange(right.Parameters);
        return new SqlFragment($"({left.Sql}) AND ({rightSql})", parameters);
    }

    private static string ShiftParameterPlaceholders(string sql, int offset)
    {
        if (offset == 0)
        {
            return sql;
        }

        return System.Text.RegularExpressions.Regex.Replace(
            sql,
            @"@p(\d+)",
            match =>
            {
                var index = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                return $"@p{index + offset}";
            },
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    private static partial class RlsLog
    {
        [LoggerMessage(EventId = 4560, Level = LogLevel.Warning,
            Message = "RLS service-name resolution failed for layer '{Layer}'; policy resolution was refused")]
        public static partial void ServiceResolutionFailed(ILogger logger, string layer, Exception exception);
    }

    // A job-execution scope with no submitter snapshot refuses the read instead of returning every row.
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
                "This job carries no submitter security context, so row-level security cannot be enforced on its reads.");
        }

        return JobSecurityContextCapture.Restore(scope.Submitter);
    }
}
