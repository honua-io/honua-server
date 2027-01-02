// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class McpPlatformOpsReaderTests
{
    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(OperationGatewayOutcome.Blocked, "Blocked")]
    [InlineData(OperationGatewayOutcome.Failed, "Failed")]
    [InlineData(OperationGatewayOutcome.Indeterminate, "Indeterminate")]
    public async Task ProposePlatformReleaseConvergence_NoTargetWasProposed_ReportsThatInsteadOfCompleted(
        OperationGatewayOutcome targetOutcome, string expected)
    {
        var gateway = new RecordingGateway(new OperationGatewayResult
        {
            Outcome = targetOutcome,
            Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"),
            Message = "the target refused the change",
        });
        using var services = CreateServices(gateway);

        var output = await CreateReader(services: services).ProposePlatformReleaseConvergenceAsync(
            CreatePrincipal(), new McpPlatformReleaseConvergenceArgument(), CancellationToken.None);

        output.Outcome.Should().Be(expected);
        output.RequiresApproval.Should().BeFalse();
        output.Message.Should().Contain("serving-us-west").And.Contain("the target refused the change");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_OpsActionItsReplayMayRun_IsFiled()
    {
        var gateway = FindingGateway();

        var receipt = await ProposeOpsActionAsync(gateway, "alerts.redrive_dead_letters", OperatorScopeCatalog.Full);

        receipt.ProposalId.Should().Be("deployment-proposal");
        gateway.ProposalCalls.Should().Be(1);
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("alerts.redrive_dead_letters", OperatorScopeCatalog.Create)]
    [InlineData("workload.restart_ecs", OperatorScopeCatalog.Full)]
    public async Task ProposeFinding_OpsActionItsReplayMayNotRun_IsRefusedAndFilesNothing(string action, string scope)
    {
        var gateway = FindingGateway();

        var propose = () => ProposeOpsActionAsync(gateway, action, scope);

        await propose.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        gateway.ProposalCalls.Should().Be(0);
    }

    private static async Task<McpProposeOperationOutput> ProposeOpsActionAsync(RecordingGateway gateway, string action, string scope)
    {
        using var services = CreateServices(gateway, findings: OpsActionFinding(action));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "ops-agent"),
            new Claim(OperatorScopeCatalog.ScopeGovernedClaimType, OperatorScopeCatalog.ScopeGovernedClaimValue),
            new Claim(OperatorScopeCatalog.ScopeClaimType, scope),
        ], "test"));

        return await CreateReader(services: services).ProposeFindingAsync(principal,
            new McpProposeFindingArgument { FindingId = "deployment-fixture", CandidateId = "serving-us-west" }, CancellationToken.None);
    }

    private static IOpsFindingsEvidenceSource OpsActionFinding(string action)
    {
        var evaluation = DeploymentFindingFixture("complete");
        var finding = evaluation.Findings.Single();
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(evaluation with
        {
            Findings = [finding with
            {
                RecommendedAction = finding.RecommendedAction! with
                {
                    Kind = OperationClass.AdminConfigChange,
                    ActionDiscriminator = action,
                    ExecutionPayload = JsonSerializer.Serialize(new Dictionary<string, string> { ["action"] = action, ["target"] = "ops" }),
                },
            }],
        });
        return source;
    }
}
