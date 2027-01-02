// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class ApprovedOperationRequesterFilterTests
{
    private const string OperationId = "admin.exports.create";
    private const string Route = "/api/v1/admin/exports";
    private const string Requester = "bearer:subject:https%3A%2F%2Fidentity.example:operator";

    private static readonly Guid RequesterKey = Guid.Parse("5b0c0e52-6f0e-4bb4-9a57-0a5b7f6c9a11");

    private static readonly ExportCreateRequest Approved = new()
    {
        Source = new ExportSourceRequest { Kind = "layer", ServiceId = "parcels", LayerId = 0 },
        ExportId = "approved",
    };

    [UnitTest]
    public async Task InvokeAsync_ApprovedCredential_RunsTheApprovedRequestAsItsRequester()
    {
        using var services = Services("valid");
        var context = Context(services, "valid");
        var credential = context.User;
        ClaimsPrincipal? ranAs = null;

        await InvokeAsync(context, "valid", invocation =>
        {
            ranAs = invocation.HttpContext.User;
            return ValueTask.FromResult<object?>(null);
        });

        ranAs.Should().NotBeNull();
        ranAs!.IsInRole("admin").Should().BeTrue();
        ranAs.IsInRole(AdminApiKeyPermission.ApprovedOperationRole).Should().BeFalse();
        PlatformAdminAuthorization.IsAuthorized(ranAs, new TenantContextOptions { Enabled = true })
            .Should().BeFalse("the requester stays bound to the tenant of the proposal");
        JobOwnershipSecurity.ResolveOwner(ranAs).Should().Be(Requester, "the export job belongs to the requester");
        context.User.Should().BeSameAs(credential, "the requester's rights end with the handler");
    }

    [UnitTheory]
    [InlineData("lost-admin-role")]
    [InlineData("inactive")]
    [InlineData("changed-request")]
    [InlineData("grant-for-another-proposal")]
    [InlineData("credential-of-another-tenant")]
    [InlineData("proposal-of-another-tenant")]
    [InlineData("another-run")]
    [InlineData("another-operation")]
    [InlineData("finished")]
    [InlineData("changed-plan")]
    [InlineData("revoked-key")]
    [InlineData("expired-key")]
    [InlineData("reduced-key")]
    public async Task InvokeAsync_NotTheApprovedRequestOrRequester_IsRefused(string scenario)
    {
        using var services = Services(scenario);
        var context = Context(services, scenario);
        var credential = context.User;
        var ran = false;

        var result = await InvokeAsync(context, scenario, _ =>
        {
            ran = true;
            return ValueTask.FromResult<object?>(null);
        });

        ran.Should().BeFalse();
        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        context.User.Should().BeSameAs(credential);
    }

    [UnitTest]
    public async Task InvokeAsync_ApiKeyRequesterWithAValidKey_Runs()
    {
        const string scenario = "current-key";
        using var services = Services(scenario);
        var ran = false;

        await InvokeAsync(Context(services, scenario), scenario, _ =>
        {
            ran = true;
            return ValueTask.FromResult<object?>(null);
        });

        ran.Should().BeTrue();
    }

    [UnitTest]
    public async Task InvokeAsync_HandlerThrows_RestoresTheCredential()
    {
        using var services = Services("valid");
        var context = Context(services, "valid");
        var credential = context.User;

        var invoke = () => InvokeAsync(context, "valid", _ => throw new InvalidOperationException("handler"));

        await invoke.Should().ThrowAsync<InvalidOperationException>();
        context.User.Should().BeSameAs(credential);
    }

    private static async Task<object?> InvokeAsync(HttpContext context, string scenario, EndpointFilterDelegate next)
    {
        var definition = AdminOperateOperationCatalog.Definitions.Single(item => item.OperationId == OperationId);
        var request = scenario == "changed-request" ? Approved with { ExportId = "another" } : Approved;
        return await new ApprovedOperationRequesterFilter(definition, ExportProposalAuthorization.MatchesPlan)
            .InvokeAsync(EndpointFilterInvocationContext.Create(context, request), next);
    }

    private static ServiceProvider Services(string scenario)
    {
        var proposals = Substitute.For<IOperationProposalStore>();
        proposals.GetAsync("proposal", Arg.Any<CancellationToken>()).Returns(Proposal(scenario));
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("public");
        var memberships = Substitute.For<IPrincipalMembershipSource>();
        memberships.ResolveMembershipAsync("operator", "https://identity.example", Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(scenario != "inactive", [scenario == "lost-admin-role" ? "viewer" : "admin"]));
        var keys = Substitute.For<IAdminApiKeyStore>();
        keys.GetAsync(RequesterKey, Arg.Any<CancellationToken>()).Returns(KeyRecord(scenario));
        return new ServiceCollection().AddLogging().AddHttpContextAccessor()
            .AddSingleton(proposals).AddSingleton(tenant).AddSingleton(memberships).AddSingleton(keys).AddSingleton(TimeProvider.System)
            .AddSingleton<IOperationApprovalReplayVerifier, OperationApprovalReplayVerifier>()
            .AddSingleton<IAuthorizationHandler, AdminPermissionAuthorizationHandler>()
            .Configure<RbacOptions>(static _ => { })
            .AddAuthorization(static options => options.AddPolicy(
                AuthenticationExtensions.AdminPolicy,
                static policy => policy.RequireRole("admin").AddRequirements(new AdminPermissionRequirement())))
            .BuildServiceProvider();
    }

    private static AdminApiKeyRecord KeyRecord(string scenario)
    {
        var now = DateTimeOffset.UtcNow;
        return new AdminApiKeyRecord(
            RequesterKey, "requester", "hnua_", [], scenario == "reduced-key" ? ["agent", "read:*"] : ["agent", "admin:write", "read:*"], now.AddDays(-2), now.AddDays(-2),
            ExpiresAt: scenario == "expired-key" ? now.AddMinutes(-1) : now.AddDays(1),
            LastUsedAt: null,
            RotatedAt: null,
            RevokedAt: scenario == "revoked-key" ? now.AddMinutes(-1) : null,
            CreatedBy: "test");
    }

    private static OperationProposal Proposal(string scenario)
    {
        var payload = new AdminApiOperationApprovalPayload
        {
            OperationId = OperationId,
            TenantId = "public",
            Parameters = new()
            {
                ["source"] = JsonSerializer.Serialize(Approved.Source, ExportAdminJsonContext.Default.ExportSourceRequest),
                ["exportId"] = Approved.ExportId,
            },
        };
        var plan = new OperationProposalPlan
        {
            Summary = "export",
            ExecutionPayload = JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload),
        };
        return new OperationProposal
        {
            ProposalId = "proposal",
            OperationId = scenario == "another-operation" ? "admin.exports.delete" : OperationId,
            TenantId = scenario == "proposal-of-another-tenant" ? "another" : "public",
            Kind = OperationClass.AdminConfigChange,
            Status = scenario == "finished" ? OperationProposalStatus.Succeeded : OperationProposalStatus.Executing,
            ResolvedBy = "approver",
            RequestedBy = scenario.EndsWith("-key", StringComparison.Ordinal)
                ? $"{AuthenticationExtensions.ApiKeyScheme}:api-key:{RequesterKey:D}"
                : Requester,
            RequestedByRoles = ["admin"],
            Plan = plan,
            SealedPlanHash = scenario == "changed-plan" ? "another" : OperationApprovalPlanSeal.Compute(plan),
            Audit = new OperationAuditInfo { OperationInstanceId = "instance" },
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    private static DefaultHttpContext Context(IServiceProvider services, string scenario)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "POST";
        context.Request.Path = Route;
        context.Request.Headers[OperationLineageHeaders.ProposalId] = "proposal";
        context.Request.Headers[OperationLineageHeaders.OperationInstanceId] = scenario == "another-run" ? "another" : "instance";
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, AdminApiKeyPermission.ApprovedOperationRole),
            new Claim(AdminApiKeyPermission.PermissionClaimType,
                FolderOperationCredential.ProposalGrant(scenario == "grant-for-another-proposal" ? "another" : "proposal")),
            new Claim(AdminApiKeyPermission.ApprovedOperationTenantClaim,
                scenario == "credential-of-another-tenant" ? "another" : "public"),
        ], AuthenticationExtensions.ApiKeyScheme);
        identity.AddClaim(CanonicalSecurityActor.CreateStampedClaim(
            AdminApiKeyPermission.PermissionClaimType, AdminApiKeyPermission.CreateApprovedOperationGrant("POST", Route)));
        context.User = new ClaimsPrincipal(identity);
        return context;
    }
}
