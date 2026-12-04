// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

// An approved agent tool call satisfies only the approval every agent change needs, and only for what the
// proposing agent may still do: a policy component asking for its own approval, or a source job the agent
// can no longer be shown to read, stops the replay before anything runs.
public sealed class AgentToolCallReplayAuthorityTests
{
    public enum SourceJobCase
    {
        CredentialWithoutStoredGrants,
        KeyWithoutReadGrant,
        KeyHolderThatDidNotSubmitTheJob,
    }

    [UnitTest]
    [SecurityTest]
    public async Task PolicyComponentAskingForItsOwnApproval_IsNotSatisfiedByTheToolCallApproval()
    {
        var replay = new ReplayHarness
        {
            Execution = new PolicyDecision
            {
                Kind = PolicyDecisionKind.RequireApproval,
                Reason = "the security team reviews every import",
                ApprovalLane = "security-review",
            },
        };

        var run = () => replay.RunAsync(ReplayHarness.OidcAgent, sourceJobId: null);

        await run.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*the security team reviews every import*");
    }

    [UnitTest]
    [SecurityTest]
    public async Task PolicyComponentCopyingTheBuiltInDecisionText_IsNotSatisfiedByTheToolCallApproval()
    {
        var replay = new ReplayHarness { Execution = AgentApprovalRule.Decision with { } };

        var run = () => replay.RunAsync(ReplayHarness.OidcAgent, sourceJobId: null);

        await run.Should().ThrowAsync<GeoprocessingPreconditionFailedException>();
    }

    [UnitTest]
    [SecurityTest]
    public async Task BuiltInAgentApproval_IsSatisfiedByTheToolCallApproval()
    {
        var replay = new ReplayHarness { Execution = AgentApprovalRule.Decision };

        var run = () => replay.RunAsync(ReplayHarness.OidcAgent, sourceJobId: null);

        await run.Should().NotThrowAsync();
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData(SourceJobCase.CredentialWithoutStoredGrants)]
    [InlineData(SourceJobCase.KeyWithoutReadGrant)]
    [InlineData(SourceJobCase.KeyHolderThatDidNotSubmitTheJob)]
    public async Task SourceJobTheAgentCannotBeShownToRead_IsRefusedBeforeTheToolRuns(SourceJobCase sourceJobCase)
    {
        var replay = new ReplayHarness();
        var proposer = sourceJobCase switch
        {
            SourceJobCase.CredentialWithoutStoredGrants => ReplayHarness.OidcAgent,
            SourceJobCase.KeyWithoutReadGrant => await replay.CreateAgentKeyAsync(["agent"]),
            _ => await replay.CreateAgentKeyAsync(["admin:write", "agent"]),
        };
        replay.RecordJobSubmittedBy(sourceJobCase == SourceJobCase.KeyHolderThatDidNotSubmitTheJob ? "apikey:api-key:someone-else" : proposer);

        var run = () => replay.RunAsync(proposer, ReplayHarness.JobId);

        await run.Should().ThrowAsync<GeoprocessingPreconditionFailedException>().WithMessage($"*{ReplayHarness.JobId}*");
    }

    [UnitTest]
    [SecurityTest]
    public async Task SourceJobSubmittedByAnAgentKeyThatStillReadsJobs_IsPermitted()
    {
        var replay = new ReplayHarness();
        var proposer = await replay.CreateAgentKeyAsync(["admin:write", "agent"]);
        replay.RecordJobSubmittedBy(proposer);

        var run = () => replay.RunAsync(proposer, ReplayHarness.JobId);

        await run.Should().NotThrowAsync();
    }

    private sealed class ReplayHarness
    {
        public const string JobId = "job-1";

        public const string OidcAgent = "adminsession:subject:https%3A%2F%2Fidentity.example.test:agent";

        private const string Tenant = "tenant-a";

        private readonly InMemoryAdminApiKeyStore _keys = new();

        private readonly IExecutionJobStore _jobs = Substitute.For<IExecutionJobStore>();

        public PolicyDecision Execution { get; init; } = PolicyDecision.Allowed;

        public async Task<string> CreateAgentKeyAsync(IReadOnlyList<string> permissions)
        {
            var key = await _keys.CreateAsync("replay-agent", permissions, DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
            return $"apikey:api-key:{key.Record.Id:D}";
        }

        public void RecordJobSubmittedBy(string actor)
        {
            var now = DateTimeOffset.UtcNow;
            _jobs.GetAsync(JobId, Arg.Any<CancellationToken>()).Returns(new ExecutionJobRecord
            {
                OperationId = JobId,
                Status = ExecutionJobStatus.Succeeded,
                CreatedAt = now,
                UpdatedAt = now,
                Spec = new ExecutionJobSpec
                {
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "local",
                    WorkloadName = "replay-source",
                },
                Audit = new OperationAuditInfo
                {
                    RequestedBy = actor,
                    SubmitterSecurityContext = new JobSecurityContext(actor, Tenant, []) { OwnerActorId = actor },
                },
            });
        }

        public async Task RunAsync(string proposerId, string? sourceJobId)
        {
            var policy = Substitute.For<IOperationPolicyDecisionPoint>();
            policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Is<OperationRequest>(request => !request.DryRun),
                Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>()).Returns(Execution);
            policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Is<OperationRequest>(request => request.DryRun),
                Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>()).Returns(PolicyDecision.Allowed);
            var catalog = Substitute.For<IOperationCatalog>();
            catalog.GetDescriptorAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => AgentToolCallOperation.BuildDescriptor() with { OperationId = call.Arg<string>() });
            await using var services = new ServiceCollection()
                .AddSingleton(catalog)
                .AddSingleton(policy)
                .AddSingleton(_jobs)
                .AddSingleton(new OperationProposerApiKeyAuthority(TimeProvider.System, _keys))
                .BuildServiceProvider();
            var proposer = new OperationPolicyContext
            {
                PrincipalId = proposerId,
                Roles = [AgentApprovalRule.AgentRole],
                TenantId = Tenant,
            };

            await new AgentToolCallReplayAuthority(services, proposer).EnsurePermittedAsync(
                new ApprovedToolCall(new ImportTool(sourceJobId), "{}", "proposal-1"), CancellationToken.None);
        }
    }

    private sealed class ImportTool(string? sourceJobId) : IMcpApprovedReplayTool
    {
        public string Name => "honua_test_import";

        public string WorkflowFamily => "test";

        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

        public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.DatasetImport];

        public string? SourceJobId(JsonElement arguments) => sourceJobId;

        public McpToolDescriptor Describe() => throw new NotSupportedException();

        public Task<McpToolsCallResult> InvokeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<McpToolsCallResult> ProposeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
