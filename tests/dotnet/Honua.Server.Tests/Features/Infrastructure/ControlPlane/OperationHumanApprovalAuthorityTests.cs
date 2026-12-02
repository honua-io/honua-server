// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApprovalManagement)]
public sealed class OperationHumanApprovalAuthorityTests
{
    [UnitTheory]
    [InlineData((int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData((int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_AuthorizedHuman_AllowsDistinctPersonByDefault(int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        var proposal = OperationHumanApprovalTestHost.Proposal("agent:requester");

        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var evidence = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        evidence.Version.Should().Be(OperationHumanApprovalEvidence.CurrentVersion);
        evidence.ActorId.Should().Be(CanonicalSecurityActor.Resolve(human.Principal)!.ActorId);
        evidence.Channel.Should().Be(origin == AdminAuthSessionOrigin.Builtin
            ? OperationHumanApprovalEvidence.InteractivePasswordChannel
            : OperationHumanApprovalEvidence.InteractiveOidcChannel);
        review.TenantId.Should().Be(proposal.TenantId);
        evidence.PlanHash.Should().Be(proposal.SealedPlanHash);
        evidence.ProposalVersion.Should().Be(proposal.Version);
        evidence.CapabilityReference.Should().HaveLength(64);
        evidence.SessionReference.Should().HaveLength(64).And.NotBe(human.SessionId);
        review.ExpiresAt.Should().BeOnOrBefore(host.Clock.GetUtcNow().AddMinutes(5));
    }

    [UnitTheory]
    [InlineData((int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData((int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_HumanProposalSelfApproval_RefusesByDefault(int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        var actorId = CanonicalSecurityActor.Resolve(human.Principal)!.ActorId;
        var proposal = OperationHumanApprovalTestHost.Proposal(actorId);
        proposal = proposal with
        {
            Initiation = proposal.Initiation! with
            {
                Kind = OperationInitiationKind.Human,
                Channel = OperationInitiationChannel.InteractiveOidc,
            },
        };

        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData((int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData((int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_HumanProposalSelfApproval_AllowsWhenExplicitlyConfigured(int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = true });
        var human = await host.CreateHumanAsync(origin: origin);
        var actorId = CanonicalSecurityActor.Resolve(human.Principal)!.ActorId;
        var proposal = OperationHumanApprovalTestHost.Proposal(actorId);
        proposal = proposal with
        {
            Initiation = proposal.Initiation! with
            {
                Kind = OperationInitiationKind.Human,
                Channel = OperationInitiationChannel.InteractiveOidc,
            },
        };

        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var evidence = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        evidence.ActorId.Should().Be(actorId);
        evidence.Channel.Should().Be(origin == AdminAuthSessionOrigin.Builtin
            ? OperationHumanApprovalEvidence.InteractivePasswordChannel
            : OperationHumanApprovalEvidence.InteractiveOidcChannel);
    }

    [UnitTheory]
    [InlineData("jwtbearer:subject:https%3A%2F%2Fidp.example.com:person")]
    [InlineData("operatorbearer:subject:https%3A%2F%2Fidp.example.com:person")]
    [InlineData("subject:https%3A%2F%2Fidp.example.com:person@tenant:tenant-a")]
    public async Task VerifyAsync_OidcSelfApprovalAcrossChannels_RefusesDecision(string requesterId)
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(subject: "person");
        var proposal = OperationHumanApprovalTestHost.Proposal(requesterId);
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_DistinctOidcApproverForMcpProposal_AllowsDecision()
    {
        using var host = new OperationHumanApprovalTestHost();
        var approver = await host.CreateHumanAsync(subject: "person-b");
        var proposal = OperationHumanApprovalTestHost.Proposal(
            "jwtbearer:subject:https%3A%2F%2Fidp.example.com:person-a");
        host.ReviewRequest(approver);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(approver, review);

        var evidence = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(approver));

        evidence.ActorId.Should().Be(CanonicalSecurityActor.Resolve(approver.Principal)!.ActorId);
    }

    [UnitTest]
    public async Task OpenReviewAsync_ExpiredApprovalWindow_RefusesCapability()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        host.ReviewRequest(human);
        var expired = OperationHumanApprovalTestHost.Proposal() with
        {
            ApprovalExpiresAt = host.Clock.GetUtcNow().AddMinutes(-1),
        };

        var open = () => host.Authority.OpenReviewAsync(expired, host.Context);

        await open.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_AgentProposalSelfApproval_RefusesByDefault()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var actorId = CanonicalSecurityActor.Resolve(human.Principal)!.ActorId;
        var proposal = OperationHumanApprovalTestHost.Proposal(actorId);
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_SelfApprovalDisabledByConfig_RefusesHumanSelfApproval()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = false });
        var human = await host.CreateHumanAsync();
        var actorId = CanonicalSecurityActor.Resolve(human.Principal)!.ActorId;
        var proposal = OperationHumanApprovalTestHost.Proposal(actorId);
        proposal = proposal with
        {
            Initiation = proposal.Initiation! with
            {
                Kind = OperationInitiationKind.Human,
                Channel = OperationInitiationChannel.InteractiveOidc,
            },
        };
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_SingleAdminSelfApprovalEnabledByConfig_AllowsApproval()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = true });
        var human = await host.CreateHumanAsync();
        var actorId = CanonicalSecurityActor.Resolve(human.Principal)!.ActorId;
        var proposal = OperationHumanApprovalTestHost.Proposal(actorId);
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var evidence = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        evidence.ActorId.Should().Be(actorId);
    }

    [UnitTest]
    public async Task VerifyAsync_PasswordAdmin_UsesBuiltinAuthorityWhenManagedLookupIsUnavailable()
    {
        var memberships = Substitute.For<IPrincipalMembershipSource>();
        memberships.ResolveMembershipAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PrincipalMembership?>(new InvalidOperationException("unavailable")));
        using var host = new OperationHumanApprovalTestHost(options: new() { Memberships = memberships });
        var human = await host.CreateHumanAsync(origin: AdminAuthSessionOrigin.Builtin);
        var proposal = OperationHumanApprovalTestHost.Proposal();
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var evidence = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        evidence.Channel.Should().Be(OperationHumanApprovalEvidence.InteractivePasswordChannel);
        await memberships.DidNotReceiveWithAnyArgs().ResolveMembershipAsync(default!, default(string), default);
    }

    [UnitTest]
    public async Task VerifyAsync_OidcMembershipRevokedAfterReview_RefusesDecision()
    {
        var memberships = Substitute.For<IPrincipalMembershipSource>();
        memberships.ResolveMembershipAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(true, ["admin"]));
        using var host = new OperationHumanApprovalTestHost(options: new() { Memberships = memberships });
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal();
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        memberships.ResolveMembershipAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(false, []));
        host.ApproveRequest(human, review);

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData("bearer", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("bearer", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("key", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("key", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("mcp", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("mcp", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("query-token", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("query-token", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("query-key", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("query-key", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("esri", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("esri", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("embed", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("embed", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("token-header", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("token-header", (int)AdminAuthSessionOrigin.Builtin)]
    public async Task OpenReviewAsync_NonHumanTransportWithLiveCookie_RefusesCapability(string transport, int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        host.ReviewRequest(human);
        switch (transport)
        {
            case "bearer": host.Context.Request.Headers.Authorization = "Bearer noninteractive"; break;
            case "key": host.Context.Request.Headers["X-API-Key"] = "noninteractive"; break;
            case "mcp": host.Context.Request.Path = "/mcp"; break;
            case "query-key": host.Context.Request.QueryString = new("?key=noninteractive"); break;
            case "esri": host.Context.Request.Headers["X-Esri-Authorization"] = "noninteractive"; break;
            case "embed": host.Context.Request.Headers["X-Honua-Embed-Key"] = "noninteractive"; break;
            case "token-header": host.Context.Request.Headers["X-Honua-Token"] = "noninteractive"; break;
            case "query-token": host.Context.Request.QueryString = new("?token=noninteractive"); break;
        }

        var open = () => host.Authority.OpenReviewAsync(OperationHumanApprovalTestHost.Proposal(), host.Context);

        await open.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task OpenReviewAsync_UnverifiedOriginWithInteractiveClaims_RefusesCapability()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: AdminAuthSessionOrigin.Unknown);
        host.ReviewRequest(human);

        var open = () => host.Authority.OpenReviewAsync(OperationHumanApprovalTestHost.Proposal(), host.Context);

        await open.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData("version", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("version", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("proposal", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("proposal", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("tenant", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("tenant", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("requester", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("requester", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("scope", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("scope", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("operation-instance", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("operation-instance", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("plan", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("plan", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("policy", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("policy", (int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_ReviewBindingChanged_RefusesDecision(string change, int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        var proposal = OperationHumanApprovalTestHost.Proposal();
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        var changed = ChangedProposal(proposal, change);

        var verify = () => host.Authority.VerifyAsync(changed, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData("tampered", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("tampered", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("oversized", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("oversized", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("duplicate", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("duplicate", (int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_InvalidCapability_RefusesDecision(string change, int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        var proposal = OperationHumanApprovalTestHost.Proposal();
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        host.Context.Request.Headers[OperationHumanApprovalAuthority.CapabilityHeader] = change switch
        {
            "tampered" => review.Capability + "tampered",
            "oversized" => new string('x', 16385),
            _ => new StringValues([review.Capability, review.Capability]),
        };

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_SameActorDifferentSession_RefusesDecision()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal();
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        var otherSession = await host.CreateHumanAsync();
        host.ApproveRequest(otherSession, review);

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(otherSession));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData("expired", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("expired", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("logout", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("logout", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("permission", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("permission", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("mcp", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("mcp", (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("resolved", (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("resolved", (int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_AuthorityLostAfterReview_RefusesDecision(string change, int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        var proposal = OperationHumanApprovalTestHost.Proposal();
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        switch (change)
        {
            case "expired": host.Clock.Advance(TimeSpan.FromMinutes(6)); break;
            case "logout": await host.Sessions.RemoveAuthenticatedSessionAsync(human.SessionId, default); break;
            case "permission":
                host.Permissions.AuthorizeAsync(default!, default!, default!, default, default, default, default)
                    .ReturnsForAnyArgs(PermissionDecision.RequiresAuthentication());
                break;
            case "mcp": host.Context.Request.Path = "/mcp"; break;
            case "resolved": proposal = proposal with { Status = OperationProposalStatus.Succeeded }; break;
        }

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        if (change == "resolved")
            await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer awaiting human approval*");
        else
            await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task OpenReviewAsync_LegacyPendingProposal_RequiresFreshProposal()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        host.ReviewRequest(human);
        var legacy = OperationHumanApprovalTestHost.Proposal() with { Initiation = null };

        var open = () => host.Authority.OpenReviewAsync(legacy, host.Context);

        await open.Should().ThrowAsync<InvalidOperationException>().WithMessage("*fresh proposal*");
    }

    [UnitTheory]
    [InlineData("shared", true)]
    [InlineData("wrong-key", false)]
    [InlineData("wrong-audience", false)]
    public async Task VerifyAsync_IndependentProviders_RequiresSharedKeysAndAudience(string destination, bool accepted)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "honua-human-approval-" + Guid.NewGuid().ToString("N")));
        try
        {
            var sharedSessions = new InMemorySecurityTokenStore();
            using var first = new OperationHumanApprovalTestHost(DataProtectionProvider.Create(directory), sharedSessions);
            var human = await first.CreateHumanAsync();
            var proposal = OperationHumanApprovalTestHost.Proposal();
            first.ReviewRequest(human);
            var review = await first.Authority.OpenReviewAsync(proposal, first.Context);
            var keys = destination == "wrong-key" ? new EphemeralDataProtectionProvider() : DataProtectionProvider.Create(directory);
            using var second = new OperationHumanApprovalTestHost(keys, sharedSessions,
                new() { Audience = destination == "wrong-audience" ? "https://other.example.com" : "https://server.example.com" });
            second.ApproveRequest(human, review);

            var verify = () => second.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

            if (accepted) (await verify()).ActorId.Should().Be(CanonicalSecurityActor.Resolve(human.Principal)!.ActorId);
            else await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [UnitTheory]
    [InlineData(TenantContextSource.Default, true)]
    [InlineData(TenantContextSource.Header, false)]
    [InlineData(TenantContextSource.Claim, false)]
    public async Task OpenReviewAsync_GlobalProposal_OnlyIgnoresTheAnonymousDefaultTenant(
        TenantContextSource source, bool accepted)
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        host.ReviewRequest(human);
        host.Context.RequestServices.GetRequiredService<RequestTenantContext>().Set("public", source);
        var original = OperationHumanApprovalTestHost.Proposal();
        var proposal = original with { TenantId = null, Initiation = original.Initiation! with { TenantId = null } };

        var review = () => host.Authority.OpenReviewAsync(proposal, host.Context);

        if (accepted)
        {
            var capability = await review();
            host.ApproveRequest(human, capability);
            host.Context.RequestServices.GetRequiredService<RequestTenantContext>().Set("public", source);
            var decision = OperationHumanApprovalTestHost.Approval(human) with { TenantId = "public" };
            (await host.Authority.VerifyAsync(proposal, decision)).ActorId.Should().Be(decision.ApprovedBy);
        }
        else await review.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    private static OperationProposal ChangedProposal(OperationProposal proposal, string change)
    {
        var plan = proposal.Plan with { Summary = "A different operation plan" };
        var hash = OperationApprovalPlanSeal.Compute(plan);
        var policy = proposal.GuardrailDecision! with { Source = "changed-policy" };
        return change switch
        {
            "version" => proposal with { Version = proposal.Version + 1 },
            "proposal" => proposal with { ProposalId = "other-proposal" },
            "tenant" => proposal with { TenantId = "tenant-b", Initiation = proposal.Initiation! with { TenantId = "tenant-b" } },
            "requester" => proposal with { RequestedBy = "another-agent", Initiation = proposal.Initiation! with { PrincipalId = "another-agent" } },
            "operation-instance" => proposal with { Audit = proposal.Audit with { OperationInstanceId = "another-instance" } },
            "scope" => proposal with { ScopeGoverned = true, RecognizedScopes = ["honua.mcp.operate"] },
            "plan" => proposal with { Plan = plan, SealedPlanHash = hash, Initiation = proposal.Initiation! with { PlanHash = hash } },
            _ => proposal with { GuardrailDecision = policy, Initiation = proposal.Initiation! with { PolicyRevision = OperationGateway.ComputePolicyRevision(policy) } },
        };
    }
}
