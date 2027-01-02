// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

// Under two-person control, the people who received an API key count as the requester of its changes.
[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApprovalManagement)]
public sealed class OperationHumanApprovalKeyRecipientTests : IDisposable
{
    private readonly OperationHumanApprovalTestHost _host = new(options: new() { AllowSelfApproval = false });

    public void Dispose() => _host.Dispose();

    [UnitTest]
    public async Task VerifyAsync_CreatorOfTheRequestingKey_IsRefusedAndAnotherApproverIsAccepted()
    {
        var creator = await _host.CreateHumanAsync(subject: "creator");
        var another = await _host.CreateHumanAsync(subject: "another");
        var requester = await _host.IssueKeyAsync(creator);

        await AssertRefusedAsync(creator, requester, SecondApproverRequiredException.ApproverHoldsKey);
        var evidence = await ApproveAsync(_host, another, requester);

        evidence.ActorId.Should().Be(another.ActorId);
        evidence.ApproverIsRequester.Should().BeFalse();
    }

    [UnitTest]
    public async Task VerifyAsync_PersonWhoRotatedTheRequestingKey_IsRefusedLikeItsCreator()
    {
        var creator = await _host.CreateHumanAsync(subject: "creator");
        var rotator = await _host.CreateHumanAsync(subject: "rotator");
        var another = await _host.CreateHumanAsync(subject: "another");
        var requester = await _host.IssueKeyAsync(creator);
        await _host.ApiKeys.RotateAsync(KeyId(requester), [rotator.ActorId], CancellationToken.None);

        await AssertRefusedAsync(creator, requester, SecondApproverRequiredException.ApproverHoldsKey);
        await AssertRefusedAsync(rotator, requester, SecondApproverRequiredException.ApproverHoldsKey);
        (await ApproveAsync(_host, another, requester)).ActorId.Should().Be(another.ActorId);
    }

    [UnitTest]
    public async Task VerifyAsync_RevokedRequestingKey_StillRefusesItsCreator()
    {
        var creator = await _host.CreateHumanAsync(subject: "creator");
        var requester = await _host.IssueKeyAsync(creator);
        await _host.ApiKeys.RevokeAsync(KeyId(requester), CancellationToken.None);

        await AssertRefusedAsync(creator, requester, SecondApproverRequiredException.ApproverHoldsKey);
    }

    [UnitTest]
    public async Task VerifyAsync_KeyWithNoRecordedRecipient_IsRefusedForEveryApproverSayingHowToContinue()
    {
        var approver = await _host.CreateHumanAsync(subject: "approver");
        var unrecorded = await _host.IssueKeyAsync();
        var unknown = OperationHumanApprovalTestHost.KeyActorId(Guid.NewGuid());

        await AssertRefusedAsync(approver, unrecorded, SecondApproverRequiredException.KeyRecipientUnknown);
        await AssertRefusedAsync(approver, unknown, SecondApproverRequiredException.KeyRecipientUnknown);
    }

    [UnitTest]
    public async Task VerifyAsync_RequestFromTheAdministratorPassword_IsRefusedForTheBuiltInAdministratorOnly()
    {
        var builtIn = await _host.CreateHumanAsync(
            ApiKeyAuthenticationHandler.BootstrapAdminActorId.ToString("D"), AdminAuthSessionOrigin.Builtin);
        var another = await _host.CreateHumanAsync(subject: "another");
        var requester = OperationHumanApprovalTestHost.KeyActorId(ApiKeyAuthenticationHandler.BootstrapAdminActorId);

        await AssertRefusedAsync(builtIn, requester, SecondApproverRequiredException.ApproverHoldsKey);
        (await ApproveAsync(_host, another, requester)).ActorId.Should().Be(another.ActorId);
    }

    [UnitTest]
    public async Task VerifyAsync_RequestFromAnApprovedChange_IsRefusedForTheCreatorOfTheKeyBehindIt()
    {
        var creator = await _host.CreateHumanAsync(subject: "creator");
        var another = await _host.CreateHumanAsync(subject: "another");
        var replay = await _host.ApiKeys.CreateAsync(
            "approved-operation:proposal-a",
            [AdminApiKeyPermission.CreateApprovedOperationGrant("POST", "/api/v1/admin/services")],
            expiresAt: null,
            createdBy: await _host.IssueKeyAsync(creator),
            CancellationToken.None);
        var requester = OperationHumanApprovalTestHost.KeyActorId(replay.Record.Id);

        await AssertRefusedAsync(creator, requester, SecondApproverRequiredException.ApproverHoldsKey);
        (await ApproveAsync(_host, another, requester)).ActorId.Should().Be(another.ActorId);
    }

    [UnitTest]
    public async Task VerifyAsync_SelfApprovalAllowed_AcceptsTheCreatorAndAnUnrecordedKey()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = true });
        var creator = await host.CreateHumanAsync(subject: "creator");

        var own = await ApproveAsync(host, creator, await host.IssueKeyAsync(creator));
        var unrecorded = await ApproveAsync(host, creator, await host.IssueKeyAsync());

        own.ActorId.Should().Be(creator.ActorId);
        unrecorded.ActorId.Should().Be(creator.ActorId);
    }

    private async Task AssertRefusedAsync(ApprovalTestHuman approver, string requester, string reason)
    {
        var approve = () => ApproveAsync(_host, approver, requester);

        (await approve.Should().ThrowAsync<SecondApproverRequiredException>())
            .Which.Message.Should().Be("This server requires a second person to approve changes: " + reason);
    }

    private static Guid KeyId(string keyActorId) => Guid.Parse(keyActorId[(keyActorId.LastIndexOf(':') + 1)..]);

    private static async Task<OperationHumanApprovalEvidence> ApproveAsync(
        OperationHumanApprovalTestHost host, ApprovalTestHuman human, string requester)
    {
        var proposal = OperationHumanApprovalTestHost.Proposal(requester);
        host.ReviewRequest(human);
        var review = await host.Authority.OpenReviewAsync(proposal, host.Context);
        host.ApproveRequest(human, review);
        return await host.Authority.VerifyAsync(proposal, OperationHumanApprovalTestHost.Approval(human));
    }
}
