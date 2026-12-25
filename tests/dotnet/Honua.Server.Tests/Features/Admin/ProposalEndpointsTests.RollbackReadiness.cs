// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ProposalEndpointsTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_RollbackRestoreReadinessRefused_Returns409WithoutLeakingException()
    {
        var expectedDetail = ConfigureRefusedRollbackExecutor();
        var created = await CreateRollbackProposalAsync();

        created.Outcome.Should().Be(OperationGatewayOutcome.ProposalCreated);
        created.BlockingReasons.Should().Equal(expectedDetail);
        created.Message.Should().Contain(PreMigrationRestoreCodes.ReadbackIncomplete)
            .And.Contain("ControlPlane:Restore:Revisions");

        using var human = await SignInAsync();
        using var response = await human.ApproveAsync(created.ProposalId!);

        await AssertRestoreReadinessConflictAsync(response, created.ProposalId!, expectedDetail);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_RollbackRestoreReadinessRefused_RedactsAndEscapesBlockingReasons()
    {
        var decision = new RestoreDecision
        {
            Kind = RestoreDecisionKind.Refuse,
            Code = PreMigrationRestoreCodes.ReadbackIncomplete,
            Message = "Reader compatibility is unknown, so the prior image was not started.",
        };
        var expectedDetail = RestoreGuardedDeployOperationExecutor.FormatRefusal(decision);
        const string sensitiveReason = "token=c2VjcmV0, \u202E";
        _host.DeployExecutor.PlanOverride = request => Task.FromResult<OperationProposalPlan?>(new OperationProposalPlan
        {
            Summary = "Deploy rev-141 to cell",
            RiskLevel = ProposalRiskLevel.High,
            BlockingReasons = [expectedDetail, sensitiveReason],
            ExecutionPayload = request.ExecutionPayload,
        });
        _host.DeployExecutor.ExecuteOverride = (_, _) =>
            throw new PreMigrationRestoreRefusedException(decision.Code!, expectedDetail);

        var created = await CreateRollbackProposalAsync();
        using var human = await SignInAsync();
        using var response = await human.ApproveAsync(created.ProposalId!);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("code").GetString().Should().Be(PreMigrationRestoreCodes.ReadbackIncomplete);
        document.RootElement.GetProperty("blockingReasons").EnumerateArray()
            .Select(element => element.GetString())
            .Should().Equal(expectedDetail, @"token=[REDACTED], \u202E");
        json.Should().NotContain("c2VjcmV0");
        document.RootElement.GetProperty("blockingReasons")[1].GetString().Should().NotContain("\u202E");
    }

    private string ConfigureRefusedRollbackExecutor()
    {
        var decision = new RestoreDecision
        {
            Kind = RestoreDecisionKind.Refuse,
            Code = PreMigrationRestoreCodes.ReadbackIncomplete,
            Message = "Reader compatibility is unknown, so the prior image was not started.",
        };
        var expectedDetail = RestoreGuardedDeployOperationExecutor.FormatRefusal(decision);
        _host.DeployExecutor.PlanOverride = request => Task.FromResult<OperationProposalPlan?>(new OperationProposalPlan
        {
            Summary = "Deploy rev-141 to cell",
            RiskLevel = ProposalRiskLevel.High,
            BlockingReasons = [expectedDetail],
            ExecutionPayload = request.ExecutionPayload,
        });
        _host.DeployExecutor.ExecuteOverride = (_, _) =>
            throw new PreMigrationRestoreRefusedException(decision.Code!, expectedDetail);
        return expectedDetail;
    }

    private async Task<OperationGatewayResult> CreateRollbackProposalAsync()
    {
        var envelopeFactory = _fixture.Services
            .GetRequiredService<Honua.Core.Features.Operations.Abstractions.IOperationEnvelopeFactory>();
        var accepted = await envelopeFactory.CreateAcceptedAsync(
            "control-plane.deploy",
            new Honua.Core.Features.Operations.Domain.OperationPolicyContext
            {
                TenantId = "public",
                PrincipalId = "agent:ops",
                AuthorizationOutcome = "test-authorized",
            });
        var gateway = _fixture.Services.GetRequiredService<IOperationGateway>();
        var payload = new DeployExecutionPayload
        {
            TargetId = "cell",
            DesiredRevision = "rev-141",
            Rollback = true,
        }.Serialize();
        return await gateway.CreateApprovalProposalAsync(
            accepted.OperationInstanceId,
            new OperationGatewayRequest
            {
                TenantId = "public",
                OperationInstanceId = accepted.OperationInstanceId,
                CorrelationId = accepted.CorrelationId,
                Kind = OperationClass.Deploy,
                RequestedBy = "agent:ops",
                ExecutionPayload = payload,
            });
    }

    private async Task AssertRestoreReadinessConflictAsync(
        HttpResponseMessage response,
        string proposalId,
        string expectedDetail)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("code").GetString().Should().Be(PreMigrationRestoreCodes.ReadbackIncomplete);
        document.RootElement.GetProperty("status").GetInt32().Should().Be((int)HttpStatusCode.Conflict);
        document.RootElement.GetProperty("proposalStatus").GetString().Should().Be("Failed");
        document.RootElement.GetProperty("detail").GetString().Should().Be(expectedDetail);
        document.RootElement.GetProperty("proposalId").GetString().Should().Be(proposalId);
        document.RootElement.GetProperty("blockingReasons").EnumerateArray()
            .Select(element => element.GetString())
            .Should().Equal(expectedDetail);
        json.Should().NotContain("InvalidOperationException");
        json.Should().NotContain("PreMigrationRestoreRefusedException");

        var stored = await _proposalStore.GetAsync(proposalId);
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(OperationProposalStatus.Failed);
        stored.ExecutionOperationId.Should().BeNull();
        stored.ResolutionReason.Should().Be(expectedDetail);
        stored.Plan.BlockingReasons.Should().Equal(expectedDetail);
    }
}
