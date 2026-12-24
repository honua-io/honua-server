// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Authentication;

internal sealed class HonuaAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
{
    // Bounds the recorded policy reason; audit details are read by operators and exported to
    // line-oriented SIEM sinks.
    private const int MaxDenialCodeLength = 128;
    private readonly AuthorizationMiddlewareResultHandler _fallback = new();

    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(authorizeResult);

        if (authorizeResult.Challenged)
        {
            AdminSessionVerificationOutage.ThrowIfMarked(context);
        }

        if (authorizeResult.Challenged || authorizeResult.Forbidden)
        {
            await RecordAuthorizationOutcomeAsync(context, authorizeResult).ConfigureAwait(false);
        }

        if (IsMissingApproveGrant(policy, authorizeResult))
        {
            await ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status403Forbidden,
                $"The '{AdminApiKeyPermission.ApproveGrant}' grant is required to approve or reject proposals.")
                .ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        if (authorizeResult.Forbidden && DescribeAdminPermissionDenial(context, authorizeResult) is { } adminDenial)
        {
            await ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status403Forbidden, adminDenial)
                .ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await _fallback.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
    }

    // An authenticated admin credential that only lacks the permission for this request is told
    // which permission, instead of the empty or client-certificate answer of the forbidding scheme.
    // A presented client certificate keeps its own refusal.
    private static string? DescribeAdminPermissionDenial(HttpContext context, PolicyAuthorizationResult authorizeResult)
    {
        if (context.Items.ContainsKey(ClientCertificateHttpContextItems.ValidationResult))
        {
            return null;
        }

        if (HasFailureReason(authorizeResult, AdminCredentialManagementAuthorizationHandler.MissingAuthorityCode))
        {
            return AgentPrincipal.IsAgent(context)
                ? "An agent cannot manage credentials or identities, whatever its permissions; a person with full administrator access must do it."
                : "Managing credentials and identities needs full administrator access, which this sign-in or key does not have.";
        }

        var failed = authorizeResult.AuthorizationFailure?.FailedRequirements;
        if (failed is null
            || !failed.Any(static requirement => requirement is AdminPermissionRequirement)
            || failed.Any(static requirement => requirement is not AdminPermissionRequirement))
        {
            return null;
        }

        return AdminApiKeyPermission.ResolveAccessLevel(context.User) == AdminApiKeyPermission.AdminAccessLevel.Read
               && !AdminApiKeyPermission.IsSafeMethod(context.Request.Method)
            ? $"This credential has read-only admin access; {context.Request.Method} requests need the 'admin:write' permission."
            : "This credential does not have the admin permission this request needs.";
    }

    private static bool IsMissingApproveGrant(AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
        => authorizeResult.Forbidden
           && policy.Requirements.Any(static requirement => requirement is AdminApproveRequirement)
           && HasFailureReason(authorizeResult, AdminApproveAuthorizationHandler.MissingGrantCode);

    private static bool HasFailureReason(
        PolicyAuthorizationResult authorizeResult,
        string code)
        => authorizeResult.AuthorizationFailure?.FailureReasons.Any(reason =>
            string.Equals(reason.Message, code, StringComparison.Ordinal)) == true;

    private static async Task RecordAuthorizationOutcomeAsync(
        HttpContext context,
        PolicyAuthorizationResult authorizeResult)
    {
        var auditLog = context.RequestServices.GetService<IAuditLog>();
        if (auditLog is null)
        {
            return;
        }

        // A domain seam that already recorded this request's denial owns the record.
        if (AuditContextResolver.IsAuthorizationFailureAudited(context))
        {
            return;
        }

        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var status = authorizeResult.Forbidden
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status401Unauthorized;

        var auditEvent = HttpAuditEventFactory.CreateAuthOutcomeEvent(
            context,
            status,
            timeProvider.GetUtcNow(),
            ResolveGenericDenialCode(authorizeResult),
            // UseAuthorization runs before lineage attestation. A rejected request
            // never reaches that middleware, so its lineage headers are untrusted.
            includeLineage: false);

        AuditContextResolver.MarkAuthorizationFailureAudited(context);
        if (status == StatusCodes.Status401Unauthorized)
        {
            AuditContextResolver.MarkAuthenticationFailureAudited(context);
        }

        try
        {
            await auditLog.RecordAsync(auditEvent, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // The audit sink owns its own error handling; never let a sink failure change the
            // authorization response the caller receives.
        }
    }

    // Authorization handlers publish their reason as a stable code string. Carrying the first
    // one through makes the record say which requirement refused. It is bounded and stripped of
    // control characters on the way in, because a handler is free to compose its message from
    // request values.
    private static string? ResolveGenericDenialCode(PolicyAuthorizationResult authorizeResult)
    {
        var reason = authorizeResult.AuthorizationFailure?.FailureReasons.FirstOrDefault();
        return string.IsNullOrWhiteSpace(reason?.Message)
            ? null
            : LogValueRedactor.SanitizeForLog(reason.Message, MaxDenialCodeLength);
    }
}
