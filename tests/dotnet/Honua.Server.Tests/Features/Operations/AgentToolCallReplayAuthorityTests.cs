// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Geoprocessing;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

// An approved agent tool call satisfies only the approval every agent change needs; a policy component that
// asks for its own approval of the underlying operation still stops the replay before anything runs.
public sealed class AgentToolCallReplayAuthorityTests
{
    private static readonly OperationPolicyContext Proposer = new()
    {
        PrincipalId = "apikey:api-key:agent",
        Roles = [AgentApprovalRule.AgentRole],
        TenantId = "tenant-a",
    };

    [UnitTest]
    [SecurityTest]
    public async Task PolicyComponentAskingForItsOwnApproval_IsNotSatisfiedByTheToolCallApproval()
    {
        var replay = () => ReplayAsync(new PolicyDecision
        {
            Kind = PolicyDecisionKind.RequireApproval,
            Reason = "the security team reviews every import",
            ApprovalLane = "security-review",
        });

        await replay.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*the security team reviews every import*");
    }

    [UnitTest]
    [SecurityTest]
    public async Task BuiltInAgentApproval_IsSatisfiedByTheToolCallApproval()
    {
        var replay = () => ReplayAsync(AgentApprovalRule.Decision);

        await replay.Should().NotThrowAsync();
    }

    private static async Task ReplayAsync(PolicyDecision execution)
    {
        var policy = Substitute.For<IOperationPolicyDecisionPoint>();
        policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Is<OperationRequest>(request => !request.DryRun),
            Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>()).Returns(execution);
        policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Is<OperationRequest>(request => request.DryRun),
            Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>()).Returns(PolicyDecision.Allowed);
        var catalog = Substitute.For<IOperationCatalog>();
        catalog.GetDescriptorAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => AgentToolCallOperation.BuildDescriptor() with { OperationId = call.Arg<string>() });
        await using var services = new ServiceCollection().AddSingleton(catalog).AddSingleton(policy).BuildServiceProvider();

        await new AgentToolCallReplayAuthority(services, Proposer)
            .EnsurePermittedAsync(new ApprovedToolCall(new ImportOnlyTool(), "{}", "proposal-1"), CancellationToken.None);
    }

    private sealed class ImportOnlyTool : IMcpApprovedReplayTool
    {
        public string Name => "honua_test_import";

        public string WorkflowFamily => "test";

        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

        public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.DatasetImport];

        public string? SourceJobId(JsonElement arguments) => null;

        public McpToolDescriptor Describe() => throw new NotSupportedException();

        public Task<McpToolsCallResult> InvokeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<McpToolsCallResult> ProposeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
