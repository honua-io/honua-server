using System.Security.Claims;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

internal sealed class DefaultOperatorApprovalEvaluator(
    IOptions<OperatorApprovalOptions> options,
    IOptions<RbacOptions> rbacOptions,
    ILogger<DefaultOperatorApprovalEvaluator> logger,
    IServiceProvider? serviceProvider = null) : IOperatorApprovalEvaluator
{
    public ApprovalRequirement Evaluate(ClaimsPrincipal principal, OperatorAuthorizationRequest request)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                  ?? principal.FindFirstValue("sub");
        var isAgent = IsAgent(principal);

        // A server-minted approved-operation credential exists only after a person approved this exact
        // method and path, which admin authorization has already matched.
        if (AdminApiKeyPermission.IsServerMintedApprovedOperation(principal) && !isAgent)
        {
            OperatorAuthorizationLog.ApprovalNotRequired(
                logger, userId, request.ResourceType, request.Operation);
            return ApprovalRequirement.NotRequired();
        }

        // Admins bypass approval gates when configured; an agent holding an admin credential does not.
        if (options.Value.AdminExemptFromApproval && IsAdmin(principal) && !isAgent)
        {
            OperatorAuthorizationLog.ApprovalNotRequired(
                logger, userId, request.ResourceType, request.Operation);
            return ApprovalRequirement.NotRequired();
        }

        if (request.Operation == OperatorOperation.Publish && options.Value.PublishRequiresApproval)
        {
            // Deploy-publish distinction: when publishing a deployment, emit an additional
            // reason code so deploy workflows can distinguish deploy-publish from package-publish.
            var reasons = request.ResourceType == OperatorResourceType.Deployment
                ? new[] { "publish-requires-approval", "deploy-publish" }
                : new[] { "publish-requires-approval" };

            var result = ApprovalRequirement.Required("operator.publish", reasons);
            OperatorAuthorizationLog.ApprovalRequired(
                logger, userId, request.ResourceType, request.Operation, result.PolicyRef);
            return result;
        }

        if (request.Operation == OperatorOperation.Promote
            && request.WorkspaceVisibility is WorkspaceVisibility.Public or WorkspaceVisibility.Organization)
        {
            var result = ApprovalRequirement.Required("operator.promote-wide", "promote-to-wide-visibility");
            OperatorAuthorizationLog.ApprovalRequired(
                logger, userId, request.ResourceType, request.Operation, result.PolicyRef);
            return result;
        }

        if (request.RequiresExplicitApproval)
        {
            var policyRef = string.IsNullOrWhiteSpace(request.ApprovalPolicyRef)
                ? $"operator.explicit.{request.ResourceType.ToString().ToLowerInvariant()}"
                : request.ApprovalPolicyRef;
            var reasonCodes = request.ApprovalReasonCodes.Count > 0
                ? request.ApprovalReasonCodes.ToArray()
                : ["explicit-approval-required"];
            var result = ApprovalRequirement.Required(policyRef, reasonCodes);
            OperatorAuthorizationLog.ApprovalRequired(
                logger, userId, request.ResourceType, request.Operation, result.PolicyRef);
            return result;
        }

        // An agent's destructive change needs a person whatever the operator option says,
        // matching the agent approval rule for operations.
        if (request.IsDestructive && (options.Value.DestructiveActionsRequireApproval || isAgent))
        {
            // Resource-qualified policy ref: include the resource family so downstream consumers
            // get inspectable reason codes per resource type.
            var policyRef = $"operator.destructive.{request.ResourceType.ToString().ToLowerInvariant()}";
            var result = ApprovalRequirement.Required(policyRef, "destructive-action-requires-approval");
            OperatorAuthorizationLog.ApprovalRequired(
                logger, userId, request.ResourceType, request.Operation, result.PolicyRef);
            return result;
        }

        OperatorAuthorizationLog.ApprovalNotRequired(
            logger, userId, request.ResourceType, request.Operation);
        return ApprovalRequirement.NotRequired();
    }

    private bool IsAgent(ClaimsPrincipal principal)
    {
        if (AgentPrincipal.IsAgent(principal))
        {
            return true;
        }

        var httpContext = serviceProvider?.GetService<IHttpContextAccessor>()?.HttpContext;
        return httpContext is not null && AgentPrincipal.IsAgent(httpContext);
    }

    private bool IsAdmin(ClaimsPrincipal principal)
        => RbacRoleClaims.IsAdmin(principal, rbacOptions.Value, serviceProvider);
}
