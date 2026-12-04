// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

// One human yes approves a change, and the person who asked for it may give that yes.
[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApprovalManagement)]
public sealed class OperationHumanApprovalRequesterTests
{
    private const string McpRequesterOfPerson = "jwtbearer:subject:https%3A%2F%2Fidp.example.com:person";

    [UnitTheory]
    [InlineData((int)AdminAuthSessionOrigin.InteractiveOidc, (int)OperationInitiationKind.Human)]
    [InlineData((int)AdminAuthSessionOrigin.Builtin, (int)OperationInitiationKind.Human)]
    [InlineData((int)AdminAuthSessionOrigin.InteractiveOidc, (int)OperationInitiationKind.Agent)]
    [InlineData((int)AdminAuthSessionOrigin.Builtin, (int)OperationInitiationKind.Agent)]
    public async Task VerifyAsync_RequesterApprovesOwnProposalByDefault_RecordsApproverAsRequester(
        int originValue, int initiationValue)
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: (AdminAuthSessionOrigin)originValue);
        var actorId = ActorOf(human);
        var proposal = ProposalFrom(actorId, (OperationInitiationKind)initiationValue);

        var evidence = await ApproveAsync(host, human, proposal);

        evidence.ActorId.Should().Be(actorId);
        evidence.ApproverIsRequester.Should().BeTrue();
    }

    [UnitTest]
    public async Task VerifyAsync_PersonApprovesProposalTheirAgentFiledOverMcp_IsAllowedByDefault()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(subject: "person");

        var evidence = await ApproveAsync(host, human, OperationHumanApprovalTestHost.Proposal(McpRequesterOfPerson));

        evidence.ActorId.Should().Be(ActorOf(human));
        evidence.ApproverIsRequester.Should().BeTrue();
    }

    [UnitTest]
    public async Task VerifyAsync_DistinctApprover_RecordsApproverIsNotRequester()
    {
        using var host = new OperationHumanApprovalTestHost();
        var approver = await host.CreateHumanAsync(subject: "person-b");

        var evidence = await ApproveAsync(host, approver, OperationHumanApprovalTestHost.Proposal(McpRequesterOfPerson));

        evidence.ActorId.Should().Be(ActorOf(approver));
        evidence.ApproverIsRequester.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("mcp")]
    [InlineData("bearer")]
    [InlineData("key")]
    [InlineData("no-session")]
    public async Task VerifyAsync_NonHumanCallerApprovingOwnProposal_IsRefused(string transport)
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal(ActorOf(human));
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        switch (transport)
        {
            case "mcp": host.Context.Request.Path = "/mcp"; break;
            case "bearer": host.Context.Request.Headers.Authorization = "Bearer agent-token"; break;
            case "key": host.Context.Request.Headers["X-API-Key"] = "agent-key"; break;
            case "no-session": host.Context.Request.Headers.Remove("Cookie"); break;
        }

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        (await verify.Should().ThrowAsync<HumanApprovalRequiredException>())
            .Which.Should().NotBeOfType<SecondApproverRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_RequesterWithoutApprovalPermission_IsRefused()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var proposal = OperationHumanApprovalTestHost.Proposal(ActorOf(human));
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        host.Permissions.AuthorizeAsync(default!, default!, default!, default, default, default, default)
            .ReturnsForAnyArgs(PermissionDecision.RequiresAuthentication());

        var verify = () => host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData((int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData((int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyAsync_TwoPersonControlConfigured_RefusesRequesterAndNamesTheReason(int originValue)
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = false });
        var human = await host.CreateHumanAsync(origin: (AdminAuthSessionOrigin)originValue);
        var proposal = ProposalFrom(ActorOf(human), OperationInitiationKind.Human);

        var approve = () => ApproveAsync(host, human, proposal);

        (await approve.Should().ThrowAsync<SecondApproverRequiredException>())
            .WithMessage("*second person*");
    }

    [UnitTest]
    public async Task VerifyAsync_TwoPersonControlConfigured_RefusesSamePersonAcrossChannels()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = false });
        var human = await host.CreateHumanAsync(subject: "person");

        var approve = () => ApproveAsync(host, human, OperationHumanApprovalTestHost.Proposal(McpRequesterOfPerson));

        await approve.Should().ThrowAsync<SecondApproverRequiredException>();
    }

    [UnitTest]
    public async Task VerifyAsync_TwoPersonControlConfigured_AllowsAnotherPerson()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = false });
        var approver = await host.CreateHumanAsync(subject: "person-b");

        var evidence = await ApproveAsync(host, approver, OperationHumanApprovalTestHost.Proposal(McpRequesterOfPerson));

        evidence.ApproverIsRequester.Should().BeFalse();
    }

    private static string ActorOf(ApprovalTestHuman human) => CanonicalSecurityActor.Resolve(human.Principal)!.ActorId;

    private static OperationProposal ProposalFrom(string requester, OperationInitiationKind kind)
    {
        var proposal = OperationHumanApprovalTestHost.Proposal(requester);
        return kind == OperationInitiationKind.Human
            ? proposal with
            {
                Initiation = proposal.Initiation! with
                {
                    Kind = OperationInitiationKind.Human,
                    Channel = OperationInitiationChannel.InteractiveOidc,
                },
            }
            : proposal;
    }

    private static async Task<OperationHumanApprovalEvidence> ApproveAsync(
        OperationHumanApprovalTestHost host, ApprovalTestHuman human, OperationProposal proposal)
    {
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        return await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
    }
}
