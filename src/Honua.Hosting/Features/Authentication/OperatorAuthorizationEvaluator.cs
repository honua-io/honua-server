using System.Collections.Frozen;
using System.Security.Claims;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;

namespace Honua.Infrastructure.Authentication;

internal sealed class OperatorAuthorizationEvaluator(
    IServiceScopeFactory scopeFactory,
    IOptions<RbacOptions> rbacOptions,
    ILogger<OperatorAuthorizationEvaluator> logger,
    IServiceProvider? serviceProvider = null) : IOperatorAuthorizationEvaluator
{
    public async Task<AccessDecision> EvaluateAsync(ClaimsPrincipal principal, OperatorAuthorizationRequest request, CancellationToken cancellationToken = default)
    {
        if (request is
            {
                ResourceType: OperatorResourceType.Workspace,
                WorkspaceVisibility: WorkspaceVisibility.Public,
                Operation: OperatorOperation.Read or OperatorOperation.Discover
            })
        {
            OperatorAuthorizationLog.PublicWorkspaceAllowed(logger, request.Operation, request.ResourceId);
            return AccessDecision.Allowed();
        }

        if (principal.Identity is not { IsAuthenticated: true })
        {
            OperatorAuthorizationLog.AuthenticationRequired(logger, request.ResourceType, request.Operation);
            return AccessDecision.RequiresAuth("Authentication is required for operator resources.");
        }

        var userId = ResolveGrantSubjectId(principal);
        var roleNames = RbacRoleClaims.Enumerate(principal, rbacOptions.Value, serviceProvider);
        var isAdmin = roleNames.Any(role =>
            string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase));

        if (isAdmin)
        {
            OperatorAuthorizationLog.AdminBypassed(logger, userId, request.ResourceType, request.Operation);
            return AccessDecision.Allowed();
        }

        if (IsAllowedByApiKeyGrants(principal, roleNames, request))
        {
            OperatorAuthorizationLog.GrantedByApiKey(logger, userId, request.ResourceType, request.Operation);
            return AccessDecision.Allowed();
        }

        if (request.ResourceType == OperatorResourceType.Workspace)
        {
            switch (request.WorkspaceVisibility)
            {
                case null:
                    OperatorAuthorizationLog.WorkspaceMissingVisibility(logger, userId);
                    return AccessDecision.Forbidden("Workspace access denied: visibility context is required.");

                case WorkspaceVisibility.Public
                    when request.Operation is not (OperatorOperation.Read or OperatorOperation.Discover):
                    OperatorAuthorizationLog.PublicWorkspaceMutationDenied(logger, userId, request.Operation);
                    return AccessDecision.Forbidden("Public workspaces are read-only.");

                case WorkspaceVisibility.Personal:
                    if (request.WorkspaceOwnerId is null)
                    {
                        OperatorAuthorizationLog.PersonalWorkspaceMissingOwner(logger, userId);
                        return AccessDecision.Forbidden("Personal workspace access denied: owner context is required.");
                    }

                    if (!string.Equals(userId, request.WorkspaceOwnerId, StringComparison.Ordinal))
                    {
                        OperatorAuthorizationLog.WorkspaceOwnershipDenied(logger, userId, request.WorkspaceOwnerId);
                        return AccessDecision.Forbidden("Personal workspace access denied: principal is not the workspace owner.");
                    }

                    break;

                case WorkspaceVisibility.Shared:
                    if (request.WorkspaceScopeId is null)
                    {
                        OperatorAuthorizationLog.SharedWorkspaceMissingScope(logger, userId);
                        return AccessDecision.Forbidden("Shared workspace access denied: scope context is required.");
                    }

                    if (!HasScopeClaim(principal, rbacOptions.Value.WorkspaceScopeClaimType, request.WorkspaceScopeId))
                    {
                        OperatorAuthorizationLog.SharedWorkspaceScopeDenied(logger, userId, request.WorkspaceScopeId);
                        return AccessDecision.Forbidden("Shared workspace access denied: principal is not in the workspace scope.");
                    }

                    break;
            }
        }

        if (roleNames.Count == 0)
        {
            OperatorAuthorizationLog.PermissionDenied(logger, userId, request.ResourceType, request.Operation, request.ResourceId);
            return AccessDecision.Forbidden("No operator-eligible roles assigned.");
        }

        // This evaluator is a singleton, but IRoleStore may be a scoped durable provider
        // (PostgresRoleStore depends on the scoped connection provider). Resolve it within a
        // fresh scope per evaluation so the singleton never captures a scoped dependency.
        // EffectivePermissions is fully materialised before the scope is disposed.
        EffectivePermissions effective;
        using (var scope = scopeFactory.CreateScope())
        {
            var roleStore = scope.ServiceProvider.GetRequiredService<IRoleStore>();
            effective = await roleStore.GetEffectivePermissionsAsync(
                userId ?? string.Empty, roleNames, cancellationToken).ConfigureAwait(false);
        }

        var permissions = effective.Permissions;
        for (var i = 0; i < permissions.Count; i++)
        {
            if (MatchesOperatorGrant(permissions[i], request))
            {
                OperatorAuthorizationLog.PermissionGranted(
                    logger, userId, request.ResourceType, request.Operation, request.ResourceId);
                return AccessDecision.Allowed();
            }
        }

        OperatorAuthorizationLog.PermissionDenied(
            logger, userId, request.ResourceType, request.Operation, request.ResourceId);
        return AccessDecision.Forbidden(
            $"No matching operator permission for {request.ResourceType}.{request.Operation}.");
    }

    // An API key has no role in IRoleStore: its own grants, already enforced by the admin endpoints, decide here.
    // Every other mutating operation needs the admin role.
    private static bool IsAllowedByApiKeyGrants(
        ClaimsPrincipal principal, IReadOnlyCollection<string> roleNames, OperatorAuthorizationRequest request)
    {
        var isCatalogDiscovery = request is { ResourceType: OperatorResourceType.Catalog, Operation: OperatorOperation.Discover };
        if (HasRole(roleNames, AdminApiKeyPermission.ScopedAdminRole))
        {
            var accessLevel = AdminApiKeyPermission.ResolveAccessLevel(principal);
            if (((request.Operation == OperatorOperation.Read || isCatalogDiscovery)
                    && accessLevel >= AdminApiKeyPermission.AdminAccessLevel.Read)
                || (request is { ResourceType: OperatorResourceType.PublishedService, Operation: OperatorOperation.Publish }
                    && accessLevel == AdminApiKeyPermission.AdminAccessLevel.Write))
            {
                return true;
            }
        }

        // Catalog discovery lists only the layers and services the key's read grants cover.
        return isCatalogDiscovery
            && HasRole(roleNames, LayerScopedWriteKey.ScopedKeyRole)
            && LayerScopedWriteKey.HasReadGrant(principal);
    }

    private static bool HasRole(IReadOnlyCollection<string> roleNames, string expected)
        => roleNames.Any(role => string.Equals(role, expected, StringComparison.OrdinalIgnoreCase));

    // An API-key principal has neither NameIdentifier nor sub, so the subject falls through the key id and then the key name; otherwise every key shares one empty subject.
    private static string? ResolveGrantSubjectId(ClaimsPrincipal principal)
    {
        var candidate = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            return candidate;
        }

        candidate = principal.FindFirstValue("sub");
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            return candidate;
        }

        candidate = principal.FindFirstValue("api_key_id");
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            return candidate;
        }

        candidate = principal.FindFirstValue("api_key_name");
        return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
    }

    private bool MatchesOperatorGrant(PermissionGrant grant, OperatorAuthorizationRequest request)
    {
        if (!IsResourceTypeMatch(grant.Service, request.ResourceType))
            return false;

        if (!IsOperationMatch(grant.Operation, request.Operation))
            return false;

        if (grant.Layer.Length == 1 && grant.Layer[0] == '*')
            return true;

        if (request.ResourceId is null)
            return false;

        return string.Equals(grant.Layer, request.ResourceId, StringComparison.Ordinal);
    }

    internal const string OperatorServicePrefix = "operator:";
    internal const string OperatorWildcardService = "operator:*";

    private static readonly FrozenDictionary<string, OperatorResourceType> ResourceTypesByService =
        Enum.GetValues<OperatorResourceType>()
            .ToFrozenDictionary(
                static resourceType => OperatorServicePrefix + resourceType,
                static resourceType => resourceType,
                StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, OperatorOperation> OperationsByName =
        Enum.GetValues<OperatorOperation>()
            .ToFrozenDictionary(
                static operation => operation.ToString(),
                static operation => operation,
                StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<string> ReservedOperatorServices
        => ResourceTypesByService.Keys.Append(OperatorWildcardService);

    private bool IsResourceTypeMatch(string service, OperatorResourceType requested)
    {
        // Operator grants live strictly under the "operator:" namespace ("operator:*" or
        // "operator:<ResourceType>"). Exact dictionary lookup rejects numeric strings, comma
        // flags, wildcard data grants ("*"), and data-plane service names that happen to match
        // an OperatorResourceType enum member (such as "job", "process", or "catalog").
        if (string.Equals(service, OperatorWildcardService, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!ResourceTypesByService.TryGetValue(service, out var parsed))
        {
            OperatorAuthorizationLog.UnrecognizedResourceType(logger, service);
            return false;
        }

        return parsed == requested;
    }

    private static bool IsOperationMatch(string operation, OperatorOperation requested)
    {
        if (operation.Length == 1 && operation[0] == '*')
            return true;

        return OperationsByName.TryGetValue(operation, out var parsed)
            && parsed == requested;
    }

    private static bool HasScopeClaim(ClaimsPrincipal principal, string claimType, string scopeId)
    {
        return principal.Claims.Any(claim =>
            string.Equals(claim.Type, claimType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(claim.Value, scopeId, StringComparison.Ordinal));
    }
}
