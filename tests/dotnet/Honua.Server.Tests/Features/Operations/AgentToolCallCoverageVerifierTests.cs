// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

// An approved agent tool call covers the operations its own tool runs, in its tenant, while it is executing.
public sealed class AgentToolCallCoverageVerifierTests
{
    private const string Tenant = "tenant-a";

    private static readonly OperationApprovalCoverage Coverage = new("proposal-1", "opinst-1", "plan-hash");

    [UnitTest]
    [SecurityTest]
    public async Task OperationTheApprovedToolRuns_IsCovered()
        => (await CoversAsync(new CoverageCase())).Should().BeTrue();

    [UnitTest]
    [SecurityTest]
    public async Task OperationTheApprovedToolDoesNotRun_IsNotCovered()
        => (await CoversAsync(new CoverageCase { OperationId = "admin.connections.delete" })).Should().BeFalse();

    [UnitTest]
    [SecurityTest]
    public async Task SubmissionInAnotherTenant_IsNotCovered()
        => (await CoversAsync(new CoverageCase { CallerTenant = "tenant-b" })).Should().BeFalse();

    [UnitTest]
    [SecurityTest]
    public async Task ProposalOfAnotherKind_IsNotCovered()
        => (await CoversAsync(new CoverageCase { ProposalOperationId = "service.publish" })).Should().BeFalse();

    [UnitTest]
    [SecurityTest]
    public async Task ProposalThatIsNotExecuting_IsNotCovered()
        => (await CoversAsync(new CoverageCase { Executing = false })).Should().BeFalse();

    private sealed record CoverageCase
    {
        public string OperationId { get; init; } = PublishServiceTool.PublishOperationId;

        public string CallerTenant { get; init; } = Tenant;

        public string ProposalOperationId { get; init; } = McpApprovedToolCall.OperationId;

        public bool Executing { get; init; } = true;
    }

    private static async Task<bool> CoversAsync(CoverageCase testCase)
    {
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(Coverage.ProposalId, Arg.Any<CancellationToken>()).Returns(new OperationProposal
        {
            ProposalId = Coverage.ProposalId,
            TenantId = Tenant,
            OperationId = testCase.ProposalOperationId,
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.Executing,
            Plan = new OperationProposalPlan
            {
                ExecutionPayload = JsonSerializer.Serialize(
                    new AgentToolCallApprovalPayload { ToolName = PublishTool.ToolName, Arguments = "{}", TenantId = Tenant },
                    AgentToolCallApprovalJsonContext.Default.AgentToolCallApprovalPayload),
            },
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        });
        var replay = Substitute.For<IOperationApprovalReplayVerifier>();
        replay.VerifyAsync(Coverage.ProposalId, Coverage.OperationInstanceId, Coverage.PlanHash, Arg.Any<CancellationToken>())
            .Returns(testCase.Executing);
        await using var services = new ServiceCollection().AddSingleton<IMcpTool>(new PublishTool()).BuildServiceProvider();
        var verifier = new AgentToolCallCoverageVerifier(store, replay, services);

        return await verifier.CoversAsync(new OperationCoverageClaim(
            Coverage, testCase.OperationId, new OperationPolicyContext { PrincipalId = "person-a", TenantId = testCase.CallerTenant }));
    }

    private sealed class PublishTool : IMcpApprovedReplayTool
    {
        public const string ToolName = "honua_test_publish";

        public string Name => ToolName;

        public string WorkflowFamily => "test";

        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ProposesChange;

        public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.DatasetImport, ReplayedOperation.ServicePublish];

        public string? SourceJobId(JsonElement arguments) => null;

        public McpProposalDescription DescribeProposal(JsonElement arguments) => throw new NotSupportedException();

        public McpToolDescriptor Describe() => throw new NotSupportedException();

        public Task<McpToolsCallResult> InvokeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<McpToolsCallResult> ProposeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
