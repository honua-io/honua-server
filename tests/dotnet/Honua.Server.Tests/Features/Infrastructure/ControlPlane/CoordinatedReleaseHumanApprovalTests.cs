// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Security;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class CoordinatedReleaseHumanApprovalTests
{
    [UnitTheory]
    [InlineData(CoordinatedReleaseStep.ContainerRollout, true, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData(CoordinatedReleaseStep.ContainerRollout, true, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData(CoordinatedReleaseStep.ContainerRollout, false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData(CoordinatedReleaseStep.ContainerRollout, false, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData(CoordinatedReleaseStep.MetadataAndSchema, true, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData(CoordinatedReleaseStep.MetadataAndSchema, true, (int)AdminAuthSessionOrigin.Builtin)]
    [InlineData(CoordinatedReleaseStep.MetadataAndSchema, false, (int)AdminAuthSessionOrigin.InteractiveOidc)]
    [InlineData(CoordinatedReleaseStep.MetadataAndSchema, false, (int)AdminAuthSessionOrigin.Builtin)]
    public async Task VerifyGateAsync_LiveHuman_BindsRequesterOrOtherAuthorizedPerson(
        CoordinatedReleaseStep gate, bool requesterApproves, int originValue)
    {
        var origin = (AdminAuthSessionOrigin)originValue;
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync(origin: origin);
        var actor = CanonicalSecurityActor.Resolve(human.Principal)!.ActorId;
        var operation = Workflow(gate) with
        {
            Audit = new OperationAuditInfo { RequestedBy = requesterApproves ? actor : "another-requester", TenantId = "tenant-a" },
        };
        host.GateReviewRequest(human, operation);
        var review = await host.Authority.OpenGateReviewAsync(operation, gate, host.Context);
        host.GateApproveRequest(human, operation, review);

        var evidence = await host.Authority.VerifyGateAsync(operation, gate,
            OperationHumanApprovalTestHost.Approval(human), default);

        evidence.ActorId.Should().Be(actor);
        evidence.ApproverIsRequester.Should().Be(requesterApproves);
        evidence.Channel.Should().Be(origin == AdminAuthSessionOrigin.Builtin
            ? OperationHumanApprovalEvidence.InteractivePasswordChannel
            : OperationHumanApprovalEvidence.InteractiveOidcChannel);
        evidence.WorkflowId.Should().Be(operation.OperationId);
        evidence.WorkflowVersion.Should().Be(operation.Version);
        evidence.Gate.Should().Be(gate);
        evidence.PlanHash.Should().Be(review.PlanHash);
        evidence.SessionReference.Should().HaveLength(64).And.NotBe(human.SessionId);
        evidence.CapabilityReference.Should().HaveLength(64);
        AssertExecutionAuthority(operation, gate, evidence);
    }

    private static void AssertExecutionAuthority(WorkflowOperationRecord operation, CoordinatedReleaseStep gate,
        CoordinatedReleaseHumanApproval evidence)
    {
        var approved = operation with
        {
            Version = operation.Version + 1,
            Status = WorkflowOperationStatus.Reconciling,
            CoordinatedRelease = operation.CoordinatedRelease! with
            {
                ContainerHumanApproval = gate == CoordinatedReleaseStep.ContainerRollout ? evidence : null,
                DataHumanApproval = gate == CoordinatedReleaseStep.MetadataAndSchema ? evidence : null,
            },
        };
        CoordinatedReleaseApprovalBinding.HasExecutionAuthority(approved, gate).Should().BeTrue();
        var unknownChannel = evidence with { Channel = "unverified-channel" };
        var invalid = approved with
        {
            CoordinatedRelease = approved.CoordinatedRelease! with
            {
                ContainerHumanApproval = unknownChannel,
                DataHumanApproval = unknownChannel,
            },
        };
        CoordinatedReleaseApprovalBinding.HasExecutionAuthority(invalid, gate).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("workflow")]
    [InlineData("version")]
    [InlineData("gate")]
    [InlineData("tenant")]
    [InlineData("environment")]
    [InlineData("container")]
    [InlineData("script")]
    [InlineData("requester")]
    [InlineData("requester-name")]
    [InlineData("tenant-claim-type")]
    [InlineData("package")]
    public async Task VerifyGateAsync_ReviewedTargetChanged_RefusesDecision(string change)
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var operation = Workflow();
        host.GateReviewRequest(human, operation);
        var review = await host.Authority.OpenGateReviewAsync(operation, operation.CoordinatedRelease!.CurrentStep, host.Context);
        var changed = ChangedWorkflow(operation, change);
        host.GateApproveRequest(human, changed, review);

        var verify = () => host.Authority.VerifyGateAsync(changed, changed.CoordinatedRelease!.CurrentStep,
            OperationHumanApprovalTestHost.Approval(human), default);

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData("key")]
    [InlineData("bearer")]
    [InlineData("mcp")]
    [InlineData("query")]
    public async Task OpenGateReviewAsync_NonHumanCredentialWithHumanCookie_RefusesReview(string credential)
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var operation = Workflow();
        host.GateReviewRequest(human, operation);
        switch (credential)
        {
            case "key": host.Context.Request.Headers["X-API-Key"] = "agent-key"; break;
            case "bearer": host.Context.Request.Headers.Authorization = "Bearer agent-token"; break;
            case "mcp": host.Context.Request.Path = "/mcp"; break;
            case "query": host.Context.Request.QueryString = new("?token=agent-token"); break;
        }

        var review = () => host.Authority.OpenGateReviewAsync(operation, operation.CoordinatedRelease!.CurrentStep, host.Context);

        await review.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTheory]
    [InlineData("expired")]
    [InlineData("logout")]
    [InlineData("session")]
    public async Task VerifyGateAsync_ReviewedSessionLost_RefusesDecision(string change)
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var operation = Workflow();
        host.GateReviewRequest(human, operation);
        var gate = operation.CoordinatedRelease!.CurrentStep;
        var review = await host.Authority.OpenGateReviewAsync(operation, gate, host.Context);
        if (change == "expired") host.Clock.Advance(TimeSpan.FromMinutes(6));
        if (change == "logout") await host.Sessions.RemoveAuthenticatedSessionAsync(human.SessionId, default);
        var current = change == "session" ? await host.CreateHumanAsync() : human;
        host.GateApproveRequest(current, operation, review);

        var verify = () => host.Authority.VerifyGateAsync(operation, gate,
            OperationHumanApprovalTestHost.Approval(current), default);

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
    }

    [UnitTest]
    public async Task VerifyGateAsync_SelfApprovalDisabledAcrossSchemes_RefusesDecision()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = false });
        var human = await host.CreateHumanAsync(subject: "person");
        var operation = Workflow() with
        {
            Audit = new OperationAuditInfo
            {
                RequestedBy = "jwtbearer:subject:https%3A%2F%2Fidp.example.com:person",
                TenantId = "tenant-a",
            },
        };
        host.GateReviewRequest(human, operation);
        var review = await host.Authority.OpenGateReviewAsync(operation, operation.CoordinatedRelease!.CurrentStep, host.Context);
        host.GateApproveRequest(human, operation, review);

        var verify = () => host.Authority.VerifyGateAsync(
            operation, operation.CoordinatedRelease.CurrentStep, OperationHumanApprovalTestHost.Approval(human), default);

        await verify.Should().ThrowAsync<SecondApproverRequiredException>();
        host.AuditLog.ShouldHaveRecordedDenial(operation.OperationId, "second_approver_required");
    }

    [UnitTest]
    public async Task VerifyGateAsync_TwoPersonControlAndRequestFromAKey_RefusesItsCreatorAndAcceptsAnotherApprover()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = false });
        var creator = await host.CreateHumanAsync(subject: "creator");
        var another = await host.CreateHumanAsync(subject: "another");
        var operation = Workflow() with
        {
            Audit = new OperationAuditInfo { RequestedByActorId = await host.IssueKeyAsync(creator), TenantId = "tenant-a" },
        };

        var refused = () => DecideGateAsync(host, creator, operation);

        (await refused.Should().ThrowAsync<SecondApproverRequiredException>())
            .Which.Message.Should().EndWith(SecondApproverRequiredException.ApproverHoldsKey);
        (await DecideGateAsync(host, another, operation)).ApproverIsRequester.Should().BeFalse();
    }

    private static async Task<CoordinatedReleaseHumanApproval> DecideGateAsync(
        OperationHumanApprovalTestHost host, ApprovalTestHuman human, WorkflowOperationRecord operation)
    {
        var gate = operation.CoordinatedRelease!.CurrentStep;
        host.GateReviewRequest(human, operation);
        var review = await host.Authority.OpenGateReviewAsync(operation, gate, host.Context);
        host.GateApproveRequest(human, operation, review);
        return await host.Authority.VerifyGateAsync(operation, gate, OperationHumanApprovalTestHost.Approval(human), default);
    }

    [UnitTest]
    public async Task VerifyGateAsync_ProposalCapability_RefusesCrossPurposeDecision()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        host.ReviewRequest(human);
        var proposalReview = await host.Authority.OpenReviewAsync(OperationHumanApprovalTestHost.Proposal(), host.Context);
        var operation = Workflow();
        host.GateApproveRequest(human, operation, new CoordinatedReleaseHumanReview
        {
            WorkflowId = operation.OperationId,
            WorkflowVersion = operation.Version,
            Gate = operation.CoordinatedRelease!.CurrentStep,
            PlanHash = proposalReview.PlanHash,
            ExpiresAt = proposalReview.ExpiresAt,
            Capability = proposalReview.Capability,
        });

        var verify = () => host.Authority.VerifyGateAsync(operation, operation.CoordinatedRelease.CurrentStep,
            OperationHumanApprovalTestHost.Approval(human), default);

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
        host.AuditLog.ShouldHaveRecordedDenial(operation.OperationId, "human_session_required");
    }

    [UnitTest]
    public async Task VerifyGateAsync_ApproverWithoutActorIdentity_AuditsRefusal()
    {
        using var host = new OperationHumanApprovalTestHost();
        var operation = Workflow();

        var verify = () => host.Authority.VerifyGateAsync(operation, operation.CoordinatedRelease!.CurrentStep,
            new OperationProposalApprovalContext { ApprovedBy = string.Empty, TenantId = "tenant-a" }, default);

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
        var denial = host.AuditLog.ShouldHaveRecordedDenial(operation.OperationId, "actor_identity_missing");
        denial.Actor.Should().Be(AuditEvent.AnonymousActor);
        denial.ActorType.Should().Be(AuditActorType.Anonymous);
    }

    [UnitTest]
    public async Task VerifyGateAsync_ReleaseFromAnotherTenant_AuditsTenantMismatch()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var operation = Workflow();
        operation = operation with { CoordinatedRelease = operation.CoordinatedRelease! with { RequesterTenantId = "tenant-b" } };

        var verify = () => host.Authority.VerifyGateAsync(operation, operation.CoordinatedRelease!.CurrentStep,
            OperationHumanApprovalTestHost.Approval(human), default);

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
        host.AuditLog.ShouldHaveRecordedDenial(operation.OperationId, "tenant_mismatch");
    }

    [UnitTest]
    public async Task VerifyGateAsync_GateNotAwaitingApproval_AuditsRefusal()
    {
        using var host = new OperationHumanApprovalTestHost();
        var human = await host.CreateHumanAsync();
        var operation = Workflow() with { Status = WorkflowOperationStatus.Reconciling };

        var verify = () => host.Authority.VerifyGateAsync(operation, operation.CoordinatedRelease!.CurrentStep,
            OperationHumanApprovalTestHost.Approval(human), default);

        await verify.Should().ThrowAsync<HumanApprovalRequiredException>();
        host.AuditLog.ShouldHaveRecordedDenial(operation.OperationId, "not_awaiting_approval");
    }

    private static WorkflowOperationRecord ChangedWorkflow(WorkflowOperationRecord operation, string change)
    {
        var context = operation.CoordinatedRelease!;
        return change switch
        {
            "workflow" => operation with { OperationId = "different-workflow" },
            "version" => operation with { Version = operation.Version + 1 },
            "requester-name" => operation with { CoordinatedRelease = context with { RequesterName = "changed-name" } },
            "tenant-claim-type" => operation with { CoordinatedRelease = context with { RequesterTenantClaimType = "changed-claim" } },
            "requester" => operation with { Audit = operation.Audit with { RequestedBy = "different-requester" } },
            "tenant" => operation with
            {
                Audit = operation.Audit with { TenantId = "tenant-b" },
                CoordinatedRelease = context with { RequesterTenantId = "tenant-b" }
            },
            "gate" => operation with { CoordinatedRelease = context with { CurrentStep = CoordinatedReleaseStep.MetadataAndSchema } },
            "environment" => operation with { CoordinatedRelease = context with { TargetEnvironment = "different-environment" } },
            "container" => operation with { CoordinatedRelease = context with { Container = context.Container with { DesiredImage = "different-image" } } },
            "script" => operation with
            {
                CoordinatedRelease = context with
                {
                    MetadataPlan = context.MetadataPlan with
                    { Script = context.MetadataPlan.Script with { ForwardOperations = [] } }
                }
            },
            "package" => operation with { CoordinatedRelease = context with { PackageId = "different-package" } },
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
    }

    private static WorkflowOperationRecord Workflow(CoordinatedReleaseStep gate = CoordinatedReleaseStep.ContainerRollout) => new()
    {
        OperationId = "coordinated-workflow",
        Version = 5,
        Kind = WorkflowOperationKind.CoordinatedRelease,
        Status = WorkflowOperationStatus.AwaitingApproval,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Audit = new OperationAuditInfo { RequestedBy = "requester", TenantId = "tenant-a" },
        CoordinatedRelease = new CoordinatedReleaseContext
        {
            PackageId = "reviewed-package",
            TargetEnvironment = "production",
            RequesterTenantId = "tenant-a",
            CurrentStep = gate,
            Container = new CoordinatedReleaseContainerSpec { TargetId = "deploy-target", DesiredImage = "image:v2" },
            MetadataPlan = new MetadataReleaseExecutionPlan
            {
                PackageId = "reviewed-package",
                TargetEnvironment = "production",
                ResourceSemanticId = "parcels",
                NewFieldName = "owner",
                Script = new MetadataReleaseScript
                {
                    ScriptId = "add-owner",
                    ForwardOperations = [new MetadataReleaseScriptOperation
                {
                    Kind = MetadataReleaseScriptOperationKind.AddColumn, ResourceSemanticId = "parcels", FieldName = "owner", FieldType = "String",
                }]
                },
            },
        },
    };
}
