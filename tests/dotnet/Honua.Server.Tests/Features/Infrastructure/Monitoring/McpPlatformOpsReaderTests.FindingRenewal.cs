// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

// A finding's proposal reuses its invocation while pending and gets a new one once that invocation finished.
public sealed partial class McpPlatformOpsReaderTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_ConditionRecursWithNewCounts_ReturnsPendingProposalThenRenewsAfterItFinished()
    {
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(
            DeploymentFindingFixture("complete", "Apply the declared revision; 3 replicas lag."),
            DeploymentFindingFixture("complete", "Apply the declared revision; 4 replicas lag."),
            DeploymentFindingFixture("complete", "Apply the declared revision; 5 replicas lag."));
        var auditLog = Substitute.For<IAuditLog>();
        auditLog.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>("audit-finding"));
        var instances = new VolatileOperationInstanceStore();
        var gateway = FindingGateway();
        using var services = FindingServices(gateway, source, new OperationEnvelopeFactory(instances, auditLog, TimeProvider.System));
        var reader = CreateReader(services: services);
        var argument = new McpProposeFindingArgument { FindingId = "deployment-fixture", CandidateId = "serving-us-west" };

        var first = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);
        var firstInvocation = gateway.LastRequest!.OperationInstanceId!;
        // The recording gateway does not run PersistCanonicalApprovalAsync, so advance past Accepted as OperationGateway does.
        var pending = await instances.GetAsync(firstInvocation);
        await instances.SetAsync(pending! with { Status = OperationHandleStatus.RequiresApproval });
        var whilePending = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);
        var pendingInvocation = gateway.LastRequest!.OperationInstanceId;
        var finished = await instances.GetAsync(firstInvocation);
        await instances.SetAsync(finished! with { Status = OperationHandleStatus.Completed });
        var recurrence = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);

        first.RequiresApproval.Should().BeTrue(first.Message);
        whilePending.RequiresApproval.Should().BeTrue(whilePending.Message);
        pendingInvocation.Should().Be(firstInvocation, "a pending proposal for the finding keeps its invocation");
        recurrence.RequiresApproval.Should().BeTrue(recurrence.Message);
        gateway.LastRequest!.OperationInstanceId.Should().NotBe(firstInvocation, "a finished invocation is renewed");
        gateway.ProposalCalls.Should().Be(3);
        (await instances.GetAsync(firstInvocation))!.OperationId.Should().Be("control-plane.deploy");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_RetryWhileAcceptanceInFlight_ReturnsFailureWithoutRenewing()
    {
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(
            DeploymentFindingFixture("complete", "Apply the declared revision; 3 replicas lag."),
            DeploymentFindingFixture("complete", "Apply the declared revision; 4 replicas lag."));
        var auditLog = Substitute.For<IAuditLog>();
        auditLog.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>("audit-finding"));
        var instances = new VolatileOperationInstanceStore();
        var gateway = FindingGateway();
        using var services = FindingServices(gateway, source, new OperationEnvelopeFactory(instances, auditLog, TimeProvider.System));
        var reader = CreateReader(services: services);
        var argument = new McpProposeFindingArgument { FindingId = "deployment-fixture", CandidateId = "serving-us-west" };

        var first = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);
        var firstInvocation = gateway.LastRequest!.OperationInstanceId!;
        var concurrent = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);

        first.RequiresApproval.Should().BeTrue(first.Message);
        concurrent.Outcome.Should().Be("Failed");
        concurrent.RequiresApproval.Should().BeFalse();
        gateway.ProposalCalls.Should().Be(1);
        (await instances.GetAsync(firstInvocation))!.Status.Should().Be(OperationHandleStatus.Accepted);
    }

    private static ServiceProvider FindingServices(
        IOperationGateway gateway,
        IOpsFindingsEvidenceSource findings,
        IOperationEnvelopeFactory envelopeFactory)
    {
        var services = new ServiceCollection();
        services.AddSingleton(envelopeFactory);
        services.AddSingleton(findings);
        services.AddSingleton(gateway);
        return services.BuildServiceProvider();
    }
}
