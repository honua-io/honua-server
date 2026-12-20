// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class FolderProposalReuseExpiryTests
{
    private const string Requester = "requester";
    private const string Payload = "{\"operationId\":\"folder.create\"}";
    private static readonly DateTimeOffset ExpiresAt = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void MatchesExisting_BeforeExpiry_AcceptsTheMatchingProposal()
    {
        FolderApprovalAuthorization.MatchesExisting(Proposal(Authorization()),
                Candidate(Requester, Plan(Authorization()), ExpiresAt.AddSeconds(-1)))
            .Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(1)]
    public void MatchesExisting_AtOrAfterExpiry_RejectsTheMatchingProposal(int secondsFromExpiry)
    {
        FolderApprovalAuthorization.MatchesExisting(Proposal(Authorization()),
                Candidate(Requester, Plan(Authorization()), ExpiresAt.AddSeconds(secondsFromExpiry)))
            .Should().BeFalse();
    }

    [UnitTest]
    public void MatchesExisting_BeforeExpiry_StillRequiresTheSameRequester()
    {
        var existing = Proposal(Authorization());

        FolderApprovalAuthorization.MatchesExisting(existing, Candidate("other-requester", Plan(Authorization()), ExpiresAt.AddSeconds(-1)))
            .Should().BeFalse();
    }

    [UnitTest]
    public void MatchesExisting_BeforeExpiry_StillRequiresTheSamePolicyRevision()
    {
        var existing = Proposal(Authorization());
        var changedPolicy = Plan(Authorization() with { PolicyRevision = "policy-2" });

        FolderApprovalAuthorization.MatchesExisting(existing, Candidate(Requester, changedPolicy, ExpiresAt.AddSeconds(-1)))
            .Should().BeFalse();
    }

    [UnitTest]
    public void MatchesExisting_BeforeExpiry_StillRequiresTheSameProposalPayload()
    {
        var existing = Proposal(Authorization());
        var changedPayload = Plan(Authorization()) with { ExecutionPayload = "{\"operationId\":\"folder.delete\"}" };

        FolderApprovalAuthorization.MatchesExisting(existing, Candidate(Requester, changedPayload, ExpiresAt.AddSeconds(-1)))
            .Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("999999999999999")]
    [InlineData("-999999999999999")]
    public async Task EvidenceExpiryAsync_WithOutOfRangeExpClaim_FailsClosed(string exp)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(ExpiresAt));
        context.RequestServices = services.BuildServiceProvider();
        context.User = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("exp", exp)], "test"));
        context.Features.Set<Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature>(
            new StaticAuthenticateResultFeature(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult()));
        var method = typeof(FolderApprovalAuthorization).GetMethod(
            "EvidenceExpiryAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var act = async () => await (Task<DateTimeOffset>)method.Invoke(null, [context])!;

        await act.Should().ThrowAsync<FolderProposalRefusal>();
    }

    private sealed class StaticAuthenticateResultFeature(Microsoft.AspNetCore.Authentication.AuthenticateResult result)
        : Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature
    {
        public Microsoft.AspNetCore.Authentication.AuthenticateResult? AuthenticateResult { get; set; } = result;
    }

    private static FolderProposalReuseContext Candidate(string requester, OperationProposalPlan plan, DateTimeOffset now)
        => new(new OperationGatewayRequest { Kind = OperationClass.AdminConfigChange, RequestedBy = requester },
            plan, new FixedTimeProvider(now));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static FolderRequesterAuthorization Authorization() => new()
    {
        RequesterId = Requester,
        SubjectId = "subject",
        SubjectIssuer = "issuer",
        OperationId = "folder.create",
        SnapshotEtag = "etag-1",
        PolicyRevision = "policy-1",
        ServiceIds = ["service-a"],
        ExpiresAt = ExpiresAt,
    };

    private static OperationProposalPlan Plan(FolderRequesterAuthorization authorization) => new()
    {
        ExecutionPayload = Payload,
        FolderAuthorization = authorization,
    };

    private static OperationProposal Proposal(FolderRequesterAuthorization authorization) => new()
    {
        ProposalId = "proposal",
        TenantId = "public",
        RequestedBy = Requester,
        Kind = OperationClass.AdminConfigChange,
        Status = OperationProposalStatus.AwaitingApproval,
        Plan = Plan(authorization),
        CreatedAt = ExpiresAt.AddHours(-1),
        UpdatedAt = ExpiresAt.AddHours(-1),
    };
}
