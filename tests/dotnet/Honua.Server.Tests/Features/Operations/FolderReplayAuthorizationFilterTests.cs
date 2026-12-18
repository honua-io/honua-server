// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.Operations.Policy;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.Options;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class FolderReplayAuthorizationFilterTests
{
    [UnitTheory]
    [InlineData("valid", true)]
    [InlineData("unapproved", false)]
    [InlineData("forged", false)]
    [InlineData("replayed", false)]
    [InlineData("expired", false)]
    [InlineData("wrong-operation", false)]
    [InlineData("wrong-tenant", false)]
    [InlineData("wrong-resolved-tenant", false)]
    [InlineData("wrong-instance", false)]
    [InlineData("wrong-credential", false)]
    [InlineData("ordinary", false)]
    [InlineData("wrong-folder-path", false)]
    [InlineData("wrong-proposal-lineage", false)]
    [InlineData("changed-body", false)]
    [InlineData("changed-title", false)]
    [InlineData("changed-etag", false)]
    [InlineData("changed-namespace", false)]
    [InlineData("missing-payload", false)]
    [InlineData("completed", false)]
    [InlineData("changed-plan", false)]
    [InlineData("missing-definition", false)]
    [InlineData("read-only-definition", false)]
    [InlineData("wrong-definition", false)]
    [InlineData("wrong-stored-proposal-id", false)]
    public async Task InvokeAsync_ReplayBoundary_DelegatesOnlySealedExecutingFolderOperation(string scenario, bool delegated)
    {
        var proposal = Proposal();
        if (scenario == "unapproved") proposal = proposal with { ResolvedBy = null };
        if (scenario is "wrong-proposal-lineage" or "wrong-stored-proposal-id") proposal = proposal with { ProposalId = "another" };
        if (scenario == "wrong-operation") proposal = proposal with { OperationId = "folder.delete" };
        if (scenario == "wrong-tenant") proposal = proposal with { TenantId = "another" };
        if (scenario == "completed") proposal = proposal with { Status = OperationProposalStatus.Succeeded };
        if (scenario == "missing-payload") proposal = proposal with { Plan = proposal.Plan with { ExecutionPayload = null } };
        if (scenario == "changed-plan") proposal = proposal with { SealedPlanHash = "invalid" };
        using var services = Services(proposal, scenario == "wrong-resolved-tenant" ? "another" : "public",
            scenario == "wrong-stored-proposal-id" ? "proposal" : null);
        var context = Context(scenario);
        context.RequestServices = services;
        var original = context.User;
        var invoked = false;
        var result = await InvokeWithLineageAsync(context, scenario, invocation =>
        {
            invoked = true;
            invocation.HttpContext.User.IsInRole(OperationPolicyBuiltInRules.FullAdministratorRole).Should().Be(delegated);
            return ValueTask.FromResult<object?>(null);
        });
        invoked.Should().Be(delegated || scenario == "ordinary");
        if (!invoked) result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        context.User.Should().BeSameAs(original, "delegation must end with the folder invocation");
    }

    [UnitTheory]
    [InlineData("valid", true)]
    [InlineData("unapproved", false)]
    [InlineData("wrong-instance", false)]
    [InlineData("wrong-tenant", false)]
    [InlineData("wrong-stored-proposal-id", false)]
    [InlineData("missing-proposal-grant", false)]
    [InlineData("wrong-route-grant", false)]
    [InlineData("changed-plan", false)]
    public async Task AuthorizeAsync_WithoutHttpContext_RequiresDurableApprovalBeforeDelegating(string scenario, bool authorized)
    {
        var proposal = Proposal();
        if (scenario == "unapproved") proposal = proposal with { ResolvedBy = null };
        if (scenario == "wrong-stored-proposal-id") proposal = proposal with { ProposalId = "another" };
        if (scenario == "changed-plan") proposal = proposal with { SealedPlanHash = "invalid" };
        using var services = Services(proposal, "public", "proposal");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.Role, AdminApiKeyPermission.ApprovedOperationRole),
            new Claim(ClaimTypes.Role, "custom-service-role"),
            new Claim(AdminApiKeyPermission.PermissionClaimType,
                AdminApiKeyPermission.CreateApprovedOperationGrant(scenario == "wrong-route-grant" ? "DELETE" : "PATCH", "/api/v1/admin/folders/folder")),
            new Claim(AdminApiKeyPermission.PermissionClaimType,
                FolderOperationCredential.ProposalGrant(scenario == "missing-proposal-grant" ? "another" : "proposal")),
            new Claim(AdminApiKeyPermission.ApprovedOperationTenantClaim, "public")], "ApiKey"));
        var authority = await FolderReplayAuthority.AuthorizeAsync(new FolderReplayAdmission
        {
            Principal = principal,
            OperationId = "folder.update",
            ProposalId = "proposal",
            OperationInstanceId = scenario == "wrong-instance" ? "another" : "instance",
            TenantId = scenario == "wrong-tenant" ? "another" : "public"
        }, services);
        (authority is not null).Should().Be(authorized);
        principal.IsInRole("custom-service-role").Should().BeTrue();
        principal.IsInRole(OperationPolicyBuiltInRules.FullAdministratorRole).Should().BeFalse();
        if (authority is null) return;
        authority.RequesterPrincipal.Claims.Should().NotContain(claim => claim.Type == ClaimTypes.Role);
        authority.OperatorPrincipal.IsInRole(OperationPolicyBuiltInRules.FullAdministratorRole).Should().BeTrue();
        authority.Proposal.Should().BeSameAs(proposal);
    }

    [UnitTheory]
    [InlineData("valid", true)]
    [InlineData("unapproved", false)]
    [InlineData("wrong-instance", false)]
    [InlineData("wrong-tenant", false)]
    [InlineData("wrong-requester", false)]
    [InlineData("wrong-operation", false)]
    [InlineData("wrong-stored-proposal-id", false)]
    [InlineData("changed-plan", false)]
    [InlineData("changed-context-hash", false)]
    [InlineData("completed", false)]
    public async Task AuthorizeOperationAsync_WithoutTransportCredential_RequiresBoundDurableReplay(string scenario, bool authorized)
    {
        var proposal = Proposal();
        if (scenario == "unapproved") proposal = proposal with { ResolvedBy = null };
        if (scenario == "wrong-stored-proposal-id") proposal = proposal with { ProposalId = "another" };
        if (scenario == "changed-plan") proposal = proposal with { SealedPlanHash = "invalid" };
        if (scenario == "completed") proposal = proposal with { Status = OperationProposalStatus.Succeeded };
        using var services = Services(proposal, "public", "proposal");
        var authority = await FolderReplayAuthority.AuthorizeOperationAsync(new FolderOperationReplayAdmission(
            new OperationRequest { OperationId = scenario == "wrong-operation" ? "folder.delete" : "folder.update" },
            new OperationPolicyContext
            {
                ApprovedProposalId = "proposal",
                ApprovedPlanHash = scenario == "changed-context-hash" ? "another" : proposal.SealedPlanHash,
                OperationInstanceId = scenario == "wrong-instance" ? "another" : "instance",
                PrincipalId = scenario == "wrong-requester" ? "another" : "requester",
                TenantId = scenario == "wrong-tenant" ? "another" : "public"
            }), services);
        (authority is not null).Should().Be(authorized);
        if (authority is null) return;
        authority.RequesterPrincipal.Identity!.IsAuthenticated.Should().BeTrue();
        authority.RequesterPrincipal.Claims.Should().NotContain(claim => claim.Type == ClaimTypes.Role);
        authority.OperatorPrincipal.IsInRole(OperationPolicyBuiltInRules.FullAdministratorRole).Should().BeTrue();
        authority.Proposal.Should().BeSameAs(proposal);
    }

    [UnitTheory]
    [InlineData("valid", true)]
    [InlineData("changed-command", false)]
    [InlineData("explicit-null-title", false)]
    [InlineData("changed-operation", false)]
    [InlineData("changed-etag", false)]
    [InlineData("changed-namespace", false)]
    [InlineData("changed-schema", false)]
    public async Task MatchesExecution_TypedCommandAndPreconditions_MustMatchSealedPlan(string scenario, bool matches)
    {
        using var services = Services(Proposal(), "public");
        var authority = await FolderReplayAuthority.AuthorizeAsync(new FolderReplayAdmission
        {
            Principal = Context("valid").User,
            OperationId = "folder.update",
            ProposalId = "proposal",
            OperationInstanceId = "instance",
            TenantId = "public"
        }, services);
        authority.Should().NotBeNull();
        FolderMutationCommand command = scenario switch
        {
            "changed-command" => new FolderMutationCommand.Update("folder", "Unapproved", default),
            "explicit-null-title" => new FolderMutationCommand.Update("folder", "Approved", new FolderTitleChange(null)),
            "changed-operation" => new FolderMutationCommand.Delete("folder"),
            _ => new FolderMutationCommand.Update("folder", "Approved", default)
        };
        authority!.MatchesExecution(new FolderReplayExecution
        {
            Command = command,
            ExpectedEtag = scenario == "changed-etag" ? "\"another\"" : "\"revision\"",
            Namespace = scenario == "changed-namespace" ? "another" : null,
            SchemaName = scenario == "changed-schema" ? "another" : null
        }).Should().Be(matches);
    }

    [UnitTest]
    public async Task InvokeAsync_HandlerThrows_RestoresTransportPrincipal()
    {
        using var services = Services(Proposal(), "public");
        var context = Context("valid");
        context.RequestServices = services;
        var original = context.User;
        var invoke = () => InvokeWithLineageAsync(context, "valid", _ => throw new InvalidOperationException("handler"));
        await invoke.Should().ThrowAsync<InvalidOperationException>();
        context.User.Should().BeSameAs(original);
    }

    [UnitTest]
    public async Task InvokeAsync_DelegatedAdminGrant_CannotAuthorizeDeniedService()
    {
        using var services = Services(Proposal(), "public");
        var roles = services.GetRequiredService<IRoleStore>();
        roles.GetEffectivePermissionsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectivePermissions
            {
                UserId = call.Arg<string>(),
                Roles = call.Arg<IReadOnlyList<string>>(),
                Permissions = call.Arg<IReadOnlyList<string>>().Contains(OperationPolicyBuiltInRules.FullAdministratorRole)
                    ? [new PermissionGrant { Service = "restricted", Layer = "*", Operation = "Admin" }]
                    : []
            });
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Name = "restricted" },
            AccessPolicy = new AccessPolicy { AllowedRoles = [OperationPolicyBuiltInRules.FullAdministratorRole] }
        };
        var context = Context("valid");
        context.RequestServices = services;
        var invoked = false;
        await InvokeWithLineageAsync(context, "valid", async invocation =>
        {
            invoked = true;
            invocation.HttpContext.User.IsInRole(OperationPolicyBuiltInRules.FullAdministratorRole).Should().BeTrue();
            (await AccessPolicyHelpers.RequireServiceAccessAsync(context, service, AuthorizationOperation.Admin)).Should().BeNull();
            var denied = await FolderEndpoints.RequireServiceAccessAsync(context, service);
            denied.Should().BeAssignableTo<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>()
                .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            context.User.IsInRole(OperationPolicyBuiltInRules.FullAdministratorRole).Should().BeTrue();
            return null;
        });
        invoked.Should().BeTrue("the service-policy check must actually execute");
    }

    [UnitTheory]
    [InlineData("{\"name\":\"Folder\"}", false, null)]
    [InlineData("{\"title\":null}", true, null)]
    [InlineData("{\"title\":\"Display\"}", true, "Display")]
    public void Deserialize_TitlePresence_ReflectsSuppliedJson(string json, bool specified, string? title)
    {
        var request = JsonSerializer.Deserialize(json, FolderJsonContext.Default.FolderRequest)!;
        request.TitleSpecified.Should().Be(specified);
        request.Title.Should().Be(title);
    }

    private static ServiceProvider Services(OperationProposal proposal, string tenantId, string? lookupId = null)
    {
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(lookupId ?? proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        return new ServiceCollection().AddSingleton(store).AddSingleton(tenant)
            .AddSingleton<IOperationApprovalReplayVerifier, OperationApprovalReplayVerifier>()
            .AddSingleton(Substitute.For<IRoleStore>())
            .AddSingleton<IPermissionResolver, PermissionResolver>()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions())).BuildServiceProvider();
    }

    private static OperationProposal Proposal()
    {
        var payload = new AdminApiOperationApprovalPayload
        {
            OperationId = "folder.update",
            TenantId = "public",
            Parameters = new() { ["id"] = "folder", ["name"] = "Approved", ["If-Match"] = "\"revision\"" }
        };
        var plan = new OperationProposalPlan
        {
            Summary = "update folder",
            ExecutionPayload = JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload)
        };
        return new OperationProposal
        {
            ProposalId = "proposal",
            OperationId = "folder.update",
            TenantId = "public",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.Executing,
            ResolvedBy = "approver",
            RequestedBy = "requester",
            Plan = plan,
            SealedPlanHash = OperationApprovalPlanSeal.Compute(plan),
            Audit = new OperationAuditInfo { OperationInstanceId = "instance" },
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static DefaultHttpContext Context(string scenario)
    {
        var context = new DefaultHttpContext();
        if (scenario != "missing-definition")
        {
            var operationId = scenario switch
            {
                "read-only-definition" => "folder.list",
                "wrong-definition" => "folder.delete",
                _ => "folder.update"
            };
            context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(
                AdminApiOperationCatalog.Definitions.Single(item => item.OperationId == operationId)), "folder"));
        }
        context.Request.Method = "PATCH";
        context.Request.Path = scenario == "wrong-folder-path" ? "/api/v1/admin/folders/another" : "/api/v1/admin/folders/folder";
        context.Request.Headers.IfMatch = scenario == "changed-etag" ? "\"another\"" : "\"revision\"";
        if (scenario == "changed-namespace") context.Request.QueryString = new QueryString("?namespace=other");
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.Role, scenario == "ordinary" ? "scoped-admin-key" : AdminApiKeyPermission.ApprovedOperationRole),
            new Claim(AdminApiKeyPermission.PermissionClaimType,
                AdminApiKeyPermission.CreateApprovedOperationGrant(scenario == "wrong-credential" ? "DELETE" : "PATCH", context.Request.Path.Value!)),
            new Claim(AdminApiKeyPermission.PermissionClaimType,
                FolderOperationCredential.ProposalGrant("proposal")),
            new Claim(AdminApiKeyPermission.ApprovedOperationTenantClaim, "public")], "ApiKey"));
        return context;
    }

    private static async Task<object?> InvokeWithLineageAsync(HttpContext context, string scenario, EndpointFilterDelegate next)
    {
        var clock = new ReplayClock();
        var lineage = new OperationLineageAttestationStore(clock);
        var token = lineage.Issue(new OperationPolicyContext { ProposalId = scenario == "wrong-proposal-lineage" ? "another" : "proposal", OperationInstanceId = scenario == "wrong-instance" ? "another" : "instance" });
        if (scenario == "replayed") lineage.TryConsume(token, out _);
        if (scenario == "expired") clock.Now = clock.Now.AddMinutes(6);
        context.Request.Headers[OperationLineageHeaders.Attestation] = scenario == "forged" ? "invalid" : token;
        context.Request.Headers[OperationLineageHeaders.ProposalId] = "forged-proposal";
        if (scenario == "ordinary") context.Request.Headers.Remove(OperationLineageHeaders.Attestation);
        object? result = null;
        var middleware = new OperationLineageAttestationMiddleware(async current =>
        {
            var body = scenario == "changed-title"
                ? new FolderRequest { Name = "Approved", Title = null }
                : new FolderRequest { Name = scenario == "changed-body" ? "Unapproved" : "Approved" };
            result = await new FolderReplayAuthorizationFilter().InvokeAsync(
                EndpointFilterInvocationContext.Create(current, "folder", body, current), next);
        });
        await middleware.InvokeAsync(context, lineage);
        return result ?? (context.Response.StatusCode == StatusCodes.Status403Forbidden
            ? Results.StatusCode(StatusCodes.Status403Forbidden)
            : null);
    }

    private sealed class ReplayClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
