// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.Exports;

// An Export holds what the person or agent that asked for it may read when the job runs, so the job reads with their current rights.
internal static class ExportRequester
{
    internal const string NotConfirmed =
        "The sign-in or API key that asked for this Export is no longer active, lost a role, or its rights could not be confirmed. Start the Export again.";

    internal const string AccessLost = "The requester of this Export may no longer export this Layer.";

    internal const string NoRequester =
        "This Layer has a row rule or a hidden field, and the Export has no requester whose rights decide what it may hold. Start the Export again.";

    internal static async Task<JobSecurityContext> CaptureAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var services = context.RequestServices;
        var membershipManaged = await JobSecurityContextCapture.IsManagedMembershipAsync(
            context.User, services.GetService<IPrincipalMembershipSource>(), cancellationToken).ConfigureAwait(false);
        return JobSecurityContextCapture.Capture(
            context.User, RbacOptionsOf(services), services.GetService<ITenantContext>(), membershipManaged);
    }

    internal static async Task<JobSecurityContext?> ResolveCurrentAsync(
        OperationAuditInfo audit, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (audit.UnverifiedSubmitterSecurityContext is not null)
        {
            throw new ExportException(NotConfirmed);
        }

        return audit.SubmitterSecurityContext is not { } submitted
            ? null
            : OperationProposerApiKeyAuthority.IsApiKeyActor(submitted.OwnerActorId)
                && !OperationProposerApiKeyAuthority.IsBootstrapCredentialActor(submitted.OwnerActorId)
                ? await ReadCurrentKeyAsync(submitted, services, cancellationToken).ConfigureAwait(false)
                : await ReadCurrentRolesAsync(submitted, services, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RequireLayerAccessAsync(
        (JobSecurityContext Requester, PMTilesPublishedSource Source) export, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<IAccessPolicyEvaluator>() is null)
        {
            return;
        }

        var (requester, source) = export;
        var principal = JobSecurityContextCapture.Restore(requester);
        var decision = await AccessPolicyHelpers.EvaluateResourceAccessCoreAsync(
            services,
            principal,
            requester.TenantId,
            applyTenantScope: !OperationTenantAuthorization.HasCrossTenantAccess(principal, services),
            source.Resource,
            source.Service,
            AuthorizationOperation.Export,
            cancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            throw new ExportException(AccessLost);
        }
    }

    private static async Task<JobSecurityContext> ReadCurrentKeyAsync(
        JobSecurityContext submitted, IServiceProvider services, CancellationToken cancellationToken)
    {
        var apiKeys = new OperationProposerApiKeyAuthority(
            services.GetRequiredService<TimeProvider>(), services.GetService<IAdminApiKeyStore>());
        ClaimsPrincipal principal;
        try
        {
            var key = await apiKeys.GetCurrentRecordAsync(submitted.OwnerActorId, cancellationToken).ConfigureAwait(false);
            principal = ApiKeyAuthenticationHandler.CreatePrincipal(key) ?? throw new ExportException(NotConfirmed);
        }
        catch (InvalidOperationException)
        {
            throw new ExportException(NotConfirmed);
        }

        var current = JobSecurityContextCapture.Capture(principal, RbacOptionsOf(services));
        return submitted with { Claims = current.Claims, RoleClaimType = current.RoleClaimType };
    }

    private static async Task<JobSecurityContext> ReadCurrentRolesAsync(
        JobSecurityContext submitted, IServiceProvider services, CancellationToken cancellationToken)
    {
        var membership = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            submitted, services.GetService<IPrincipalMembershipSource>(), RbacOptionsOf(services), cancellationToken).ConfigureAwait(false);
        return membership.HasRemovedRoles
            || membership.Status is JobSecurityContextMembershipStatus.Inactive or JobSecurityContextMembershipStatus.ManagedUnresolved
            ? throw new ExportException(NotConfirmed)
            : membership.Context;
    }

    private static RbacOptions RbacOptionsOf(IServiceProvider services)
        => services.GetService<IOptions<RbacOptions>>()?.Value ?? new RbacOptions();
}
