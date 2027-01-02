// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class McpPlatformOpsReaderTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_AlertRedriveWithFindingIdAlone_FilesTheProposal()
    {
        var gateway = FindingGateway();
        using var services = CreateServices(gateway, findings: AlertRedriveFinding());

        var result = await CreateReader(services: services).ProposeFindingAsync(
            CreatePrincipal(), new McpProposeFindingArgument { FindingId = "deployment-fixture" }, CancellationToken.None);

        result.ProposalId.Should().Be("deployment-proposal");
        gateway.LastRequest!.ExecutionPayload.Should().Be(OpsActionExecutionPayloads.RedriveDeadLetters());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_CandidateForAFindingWithoutATarget_SaysToLeaveItOut()
    {
        var gateway = FindingGateway();
        using var services = CreateServices(gateway, findings: AlertRedriveFinding());

        var propose = () => CreateReader(services: services).ProposeFindingAsync(
            CreatePrincipal(), new McpProposeFindingArgument { FindingId = "deployment-fixture", CandidateId = "invented" }, CancellationToken.None);

        await propose.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*without 'candidateId'*");
        gateway.ProposalCalls.Should().Be(0);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("other-target")]
    [Operation(Operations.TestInfrastructure)]
    public void ValidateCandidate_NotTheFindingsTarget_NamesTheValueToSend(string? candidateId)
    {
        var finding = DeploymentFindingFixture("complete").Findings.Single();

        var validate = () => McpPlatformOpsReader.ValidateCandidate(finding, candidateId);

        validate.Should().Throw<GeoprocessingValidationException>().WithMessage("'candidateId' must be 'serving-us-west'*");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ValidateCandidate_ComposeRestart_ActsOnlyOnTheFindingsTarget()
    {
        McpPlatformOpsReader.ValidateCandidate(ComposeRestartOf("serving-us-west"), "serving-us-west");

        var validate = () => McpPlatformOpsReader.ValidateCandidate(ComposeRestartOf("other-target"), "serving-us-west");

        validate.Should().Throw<GeoprocessingValidationException>().WithMessage("*acts on another target*");
    }

    private static OpsFinding ComposeRestartOf(string targetId) => WithAction(
        DeploymentFindingFixture("complete").Findings.Single(), OpsActionExecutionPayloads.RestartComposeService(targetId, "redis"));

    private static IOpsFindingsEvidenceSource AlertRedriveFinding()
    {
        var evaluation = DeploymentFindingFixture("complete");
        var finding = WithAction(evaluation.Findings.Single(), OpsActionExecutionPayloads.RedriveDeadLetters()) with
        {
            Subject = new OpsFindingSubject { Channel = "alert-dispatch" }
        };
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(evaluation with { Findings = [finding] });
        return source;
    }

    private static OpsFinding WithAction(OpsFinding finding, string payload) => finding with
    {
        RecommendedAction = finding.RecommendedAction! with
        {
            Kind = OperationClass.AdminConfigChange,
            ActionDiscriminator = OpsActionRequest.Parse(payload).Name,
            ExecutionPayload = payload,
        }
    };
}
