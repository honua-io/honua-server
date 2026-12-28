// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using LegacyExecutor = Honua.Core.Features.ControlPlane.Abstractions.IOperationExecutor;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApprovalManagement)]
public sealed class OperationHumanApprovalReplayTests
{
    [UnitTheory]
    [InlineData("unchanged", true, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("unchanged", true, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("scope", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("scope", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("actor", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("actor", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("plan", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("plan", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("instance", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("instance", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("initiation", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("initiation", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("missing-proof", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("missing-proof", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("pending", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("pending", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("channel", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("channel", false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData("version", false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData("version", false, (int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_ApprovedExecution_RequiresItsExactDurableHumanEvidence(string change, bool expected, int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        var proposal = OperationHumanApprovalTestHost.Proposal(CanonicalSecurityActor.Resolve(human.Principal)!.ActorId);
        proposal = proposal with
        {
            Audit = proposal.Audit with { OperationInstanceId = "approved-instance" },
            Initiation = proposal.Initiation! with
            {
                Kind = OperationInitiationKind.Human,
                Channel = OperationInitiationChannel.InteractiveOidc,
            },
        };
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        var approval = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
        proposal = proposal with
        {
            Status = OperationProposalStatus.Executing,
            ResolvedBy = approval.ActorId,
            HumanApproval = approval,
            Version = proposal.Version + 1,
        };
        var changed = change switch
        {
            "scope" => proposal with { ScopeGoverned = true, RecognizedScopes = ["honua.mcp.full"] },
            "actor" => proposal with { ResolvedBy = "another-actor" },
            "plan" => proposal with { Plan = proposal.Plan with { Summary = "different plan" } },
            "instance" => proposal with { Audit = proposal.Audit with { OperationInstanceId = "another-instance" } },
            "initiation" => proposal with { Initiation = proposal.Initiation! with { Channel = OperationInitiationChannel.Mcp } },
            "missing-proof" => proposal with { HumanApproval = null },
            "channel" => proposal with { HumanApproval = approval with { Channel = "unknown" } },
            "pending" => proposal with { Status = OperationProposalStatus.AwaitingApproval },
            "version" => proposal with { Version = approval.ProposalVersion },
            _ => proposal,
        };
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(changed);
        var verifier = new OperationApprovalReplayVerifier(store);

        var accepted = await verifier.VerifyAsync(proposal.ProposalId, "approved-instance", proposal.SealedPlanHash!);

        accepted.Should().Be(expected);
    }

    [UnitTheory]
    [InlineData(OperationProposalStatus.AwaitingApproval, false)]
    [InlineData(OperationProposalStatus.Executing, true)]
    [InlineData(OperationProposalStatus.Submitted, false)]
    public async Task VerifyAsync_LegacyRecord_PreservesOnlyAnExistingExecutionClaim(
        OperationProposalStatus status, bool expected)
    {
        var proposal = OperationHumanApprovalTestHost.Proposal() with
        {
            Initiation = null,
            HumanApproval = null,
            Status = status,
            ResolvedBy = "recorded-legacy-approver",
            Audit = new OperationAuditInfo { OperationInstanceId = "legacy-instance" }
        };
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);

        var accepted = await new OperationApprovalReplayVerifier(store).VerifyAsync(
            proposal.ProposalId, "legacy-instance", proposal.SealedPlanHash!);

        accepted.Should().Be(expected);
        proposal.HumanApproval.Should().BeNull();
    }

    [UnitTest]
    public async Task VerifyAsync_ReplayedCapabilityNonce_IsRefusedAndFreshReviewSucceeds()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal("agent:requester");
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var first = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
        first.CapabilityReference.Should().HaveLength(64);

        var replay = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
        await replay.Should().ThrowAsync<HumanApprovalRequiredException>();

        host.ReviewRequest(human);
        var freshReview = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, freshReview);
        var second = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
        second.CapabilityReference.Should().NotBe(first.CapabilityReference);
    }

    [UnitTest]
    public async Task VerifyAsync_FailedActorCheck_DoesNotBurnLegitimateCapabilityNonce()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal("agent:requester");
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var wrongActor = OperationHumanApprovalTestHost.Approval(human) with { ApprovedBy = "wrong-actor" };
        var failed = () => host.Authority.VerifyAsync(proposal, wrongActor);
        await failed.Should().ThrowAsync<HumanApprovalRequiredException>();

        var verified = await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
        verified.CapabilityReference.Should().HaveLength(64);
    }

    [UnitTheory]
    [InlineData("missing")]
    [InlineData("unavailable")]
    public async Task VerifyAsync_ReplayStoreUnavailable_FailsClosed(string mode)
    {
        ITokenReplayStore? failingStore = null;
        if (mode == "unavailable")
        {
            failingStore = Substitute.For<ITokenReplayStore>();
            failingStore.TryRegisterAsync(Arg.Any<TokenReplayRegistrationRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<TokenReplayRegistrationOutcome>(new InvalidOperationException("store unavailable")));
        }

        var options = new OperationHumanApprovalTestOptions
        {
            RegisterReplayStore = mode != "missing",
            ReplayStore = failingStore,
        };
        using var host = new OperationHumanApprovalTestHost(options: options);
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal("agent:requester");
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_RegistersCapabilityNonceWithClockSkewBuffer()
    {
        TokenReplayRegistrationRequest? captured = null;
        var replayStore = Substitute.For<ITokenReplayStore>();
        replayStore.TryRegisterAsync(Arg.Any<TokenReplayRegistrationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.ArgAt<TokenReplayRegistrationRequest>(0);
                return Task.FromResult(new TokenReplayRegistrationOutcome(Registered: true, ExistingMarker: null));
            });
        using var host = new OperationHumanApprovalTestHost(options: new OperationHumanApprovalTestOptions
        {
            ReplayStore = replayStore,
        });
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal("agent:requester");
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);

        await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        captured.Should().NotBeNull();
        captured!.Value.Lifetime.Should().Be(TimeSpan.FromMinutes(6));
    }

    [UnitTest]
    public async Task ApplyApprovedProposalAsync_WithRealApprovalAuthority_ApprovesOnceAndRefusesReplay()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal("agent:requester");
        proposal = proposal with
        {
            Audit = proposal.Audit with { OperationInstanceId = "opinst-proposal-a", CorrelationId = "corr-proposal-a" },
        };
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        var approval = OperationHumanApprovalTestHost.Approval(human);
        var ladder = Substitute.For<IGuardrailLadder>();
        ladder.Resolve(OperationClass.AdminConfigChange).Returns(new GuardrailDecision(
            GuardrailTier.RequiresApproval, OperationClass.AdminConfigChange, HonuaEdition.Community, "agent-approval-floor"));

        var firstExecutor = new RecordingAdminConfigExecutor();
        var firstGateway = CanonicalOperationGatewayTestComposition.Build(
            SingleProposalStore(proposal), ladder, [firstExecutor],
            services => services.AddSingleton<IOperationHumanApprovalVerifier>(host.Authority));

        var first = await firstGateway.ApplyApprovedProposalAsync(proposal.ProposalId, approval);

        first.Should().NotBeNull();
        first!.Status.Should().Be(OperationProposalStatus.Succeeded);
        first.HumanApproval!.CapabilityReference.Should().HaveLength(64);
        firstExecutor.ExecuteCount.Should().Be(1);

        var replayExecutor = new RecordingAdminConfigExecutor();
        var replayGateway = CanonicalOperationGatewayTestComposition.Build(
            SingleProposalStore(proposal), ladder, [replayExecutor],
            services => services.AddSingleton<IOperationHumanApprovalVerifier>(host.Authority));

        var replay = () => replayGateway.ApplyApprovedProposalAsync(proposal.ProposalId, approval);
        await replay.Should().ThrowAsync<HumanApprovalRequiredException>();
        replayExecutor.ExecuteCount.Should().Be(0);
    }

    private sealed class RecordingAdminConfigExecutor : LegacyExecutor
    {
        public int ExecuteCount { get; private set; }
        public OperationClass OperationClass => OperationClass.AdminConfigChange;

        public Task<OperationProposalPlan?> PlanAsync(
            OperationGatewayRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<OperationProposalPlan?>(new OperationProposalPlan { Summary = "config change" });

        public Task<string?> ExecuteAsync(
            OperationGatewayRequest request, string? executionPayload, CancellationToken cancellationToken = default)
        {
            ExecuteCount++;
            return Task.FromResult<string?>("executed");
        }
    }

    private static IOperationProposalStore SingleProposalStore(OperationProposal initialProposal)
    {
        var current = initialProposal;
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(initialProposal.ProposalId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<OperationProposal?>(current));
        store.TrySetAsync(Arg.Any<OperationProposal>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var next = call.ArgAt<OperationProposal>(0);
                if (next.ProposalId != current.ProposalId || next.Version != current.Version)
                    return Task.FromResult(false);
                current = next with { Version = next.Version + 1 };
                return Task.FromResult(true);
            });
        store.ListActiveAsync(Arg.Any<OperationClass?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<OperationProposal>>([current]));
        store.TryAcquireLeaseAsync(default!, default!, default, default).ReturnsForAnyArgs(Task.FromResult(true));
        store.RenewLeaseAsync(default!, default!, default, default).ReturnsForAnyArgs(Task.FromResult(true));
        return store;
    }
}
