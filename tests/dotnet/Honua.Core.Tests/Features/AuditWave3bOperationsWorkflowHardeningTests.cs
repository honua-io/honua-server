// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.PackageReview;
using Honua.Core.Features.PackageReview.Abstractions;
using Honua.Core.Features.PackageReview.Domain;
using Honua.Core.Features.Reporting.Domain;
using Honua.Core.Features.Reporting.Services;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Core.Tests.Features;

public sealed class AuditWave3bOperationsWorkflowHardeningTests
{
    [UnitTest]
    public async Task OperationEnvelopeFactory_UnboundRetryOnAcceptedEnvelope_ReturnsConflict()
    {
        var existing = new OperationHandle
        {
            OperationInstanceId = "inst-1",
            OperationId = "admin.test",
            CorrelationId = "corr-1",
            AuditId = "audit-1",
            TenantId = "tenant-a",
            Status = OperationHandleStatus.Accepted,
            Version = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var store = Substitute.For<IOperationInstanceStore>();
        store.TryCreateAsync(Arg.Any<OperationHandle>(), Arg.Any<CancellationToken>()).Returns(false);
        store.GetAsync("inst-1", Arg.Any<CancellationToken>()).Returns(existing);
        var factory = new OperationEnvelopeFactory(store, Substitute.For<IAuditLog>(), TimeProvider.System);
        var context = new OperationPolicyContext
        {
            PrincipalId = "user-1",
            TenantId = "tenant-a",
            IdempotencyKey = "idem-accepted",
            OperationInstanceId = "inst-1",
        };

        var result = await factory.CreateAcceptedAsync("admin.test", context, CancellationToken.None);

        result.Status.Should().Be(OperationHandleStatus.Failed);
        await store.DidNotReceive().TrySetAsync(Arg.Any<OperationHandle>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task OperationDispatcher_AgentWithCoveringApproval_IsNotDeniedAsRevoked()
    {
        var (dispatcher, executor) = CreateCoveredAgentDispatcher();
        var context = new OperationPolicyContext
        {
            PrincipalId = "agent-1",
            TenantId = "tenant-a",
            Roles = ["agent", "admin"],
            CoveringApproval = new OperationApprovalCoverage("prop-1", "opinst-1", "hash-1"),
        };

        var result = await dispatcher.SubmitAsync(new OperationRequest { OperationId = "service.publish" }, context);

        result.Status.Should().Be(OperationHandleStatus.Completed);
        await executor.Received(1).SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void WorkflowPackageGraphHasher_OrdersMultiPortEdgesDeterministically()
    {
        var nodes = new[]
        {
            new WorkflowNode { NodeId = "a", NodeTypeId = "t" },
            new WorkflowNode { NodeId = "b", NodeTypeId = "t" },
        };
        var baseGraph = new WorkflowGraph { Nodes = nodes };
        var e1 = new WorkflowEdge { SourceNodeId = "a", TargetNodeId = "b", SourcePort = "p1", TargetPort = "in1" };
        var e2 = new WorkflowEdge { SourceNodeId = "a", TargetNodeId = "b", SourcePort = "p2", TargetPort = "in2" };
        WorkflowPackageGraphHasher.Compute(baseGraph with { Edges = [e1, e2] })
            .Should().Be(WorkflowPackageGraphHasher.Compute(baseGraph with { Edges = [e2, e1] }));
    }

    [UnitTest]
    public async Task PackageReviewService_ReviewScopedBlocker_FailsClosed()
    {
        var services = new ServiceCollection();
        services.AddPackageReviewCore();
        var service = services.BuildServiceProvider().GetRequiredService<IPackageReviewService>();
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.Query,
            Requirements = new PackageReviewRequirements
            {
                Permissions = [new PackagePermissionRequirement { Permission = "catalog.read", Granted = false, AppliesTo = PackageReviewActionScope.Review }],
            },
        };

        var response = await service.ReviewAsync(request, new PackageReviewContext { TenantId = "t", ActorId = "u" });

        response.Status.Should().Be(PackageReviewStatus.Blocked);
        response.CanExecute.Should().BeFalse();
        response.CanPublish.Should().BeFalse();
    }

    [UnitTest]
    public void MarkdownReportRenderer_BlocksUnsafeHrefAndEscapesMarkdownDelimiters()
    {
        var renderer = new MarkdownReportRenderer();
        var report = new AnalysisReport
        {
            ReportId = "r1",
            ReportContractVersion = ReportingConstants.ContractVersionV1,
            JobId = "j1",
            ResultPackageId = "p1",
            ProcessId = "proc",
            ProcessFamily = "analytics",
            TemplateId = "tpl",
            TemplateVersion = "1",
            Summary = new Honua.Core.Features.Geoprocessing.Domain.ResultSummary { Title = "T", Description = "D" },
            NarrativeMode = NarrativeMode.Deterministic,
            Provenance = new ProvenanceRecord { Sources = [], ProcessDefinitions = [] },
            GeneratedAt = DateTimeOffset.UnixEpoch,
            Sections =
            [
                new MapEmbedSection { Caption = "Bad](evil)", MapUri = "javascript:alert(1)" },
                new ChartSection { XAxisLabel = "X|Y\nZ", ChartKind = ReportChartKind.Bar, Categories = ["c1"], Series = [new ChartSeries { Name = "s1", Values = [1d] }] },
            ],
        };

        var markdown = renderer.Render(report);

        markdown.Should().NotContain("javascript:");
        markdown.Should().Contain(@"Bad\]\(evil\)");
        markdown.Should().Contain(@"| X\|Y Z | s1 |");
    }

    private static (OperationDispatcher Dispatcher, IOperationExecutor Executor) CreateCoveredAgentDispatcher()
    {
        var catalog = Substitute.For<IOperationCatalog>();
        catalog.GetDescriptorAsync("service.publish", Arg.Any<CancellationToken>()).Returns(PublishDescriptor());
        var executor = Substitute.For<IOperationExecutor>();
        executor.OperationId.Returns("service.publish");
        executor.ValidateAsync(Arg.Any<OperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OperationValidation { IsValid = true, Status = "valid" });
        executor.SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(CompletedHandle());
        var policy = Substitute.For<IOperationPolicyDecisionPoint>();
        policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(PolicyDecision.Allowed);
        var coverage = Substitute.For<IOperationApprovalCoverageVerifier>();
        coverage.CoversAsync(Arg.Any<OperationCoverageClaim>(), Arg.Any<CancellationToken>()).Returns(true);
        var dispatcher = new OperationDispatcher(
            catalog, [executor], policy, TimeProvider.System,
            guards: new OperationActuationGuards { ApprovalCoverageVerifier = coverage });
        return (dispatcher, executor);
    }

    private static OperationDescriptor PublishDescriptor() => new()
    {
        OperationId = "service.publish",
        ProviderId = "test",
        Title = "Publish",
        Description = "Publish",
        Category = "Publishing",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
            SideEffectClass = OperationSideEffectClass.CreatesMetadata,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = false,
        },
    };

    private static OperationHandle CompletedHandle() => new()
    {
        OperationInstanceId = "op-1",
        OperationId = "service.publish",
        CorrelationId = "corr-1",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Status = OperationHandleStatus.Completed,
        PolicyDecision = PolicyDecisionKind.Allow,
    };
}
