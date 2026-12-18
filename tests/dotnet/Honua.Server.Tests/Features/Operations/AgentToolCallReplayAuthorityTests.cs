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
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

// An approved agent tool call satisfies only the approval every agent change needs, and only for what the
// proposing agent may still do: a policy component asking for its own approval, or a source job the agent
// cannot be shown to read now, stops the replay before anything runs.
public sealed class AgentToolCallReplayAuthorityTests
{
    public enum SourceJobCase
    {
        CredentialWithoutStoredGrants,
        KeyWithoutReadGrant,
        KeyHolderThatDidNotSubmitTheJob,
        LayerWriteKeyWithAdminReadGrant,
        RevokedKey,
        ExpiredKey,
        ScopesWithoutRead,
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
    [InlineData(SourceJobCase.LayerWriteKeyWithAdminReadGrant)]
    [InlineData(SourceJobCase.RevokedKey)]
    [InlineData(SourceJobCase.ExpiredKey)]
    [InlineData(SourceJobCase.ScopesWithoutRead)]
    public async Task SourceJobTheAgentCannotBeShownToRead_IsRefusedBeforeTheToolRuns(SourceJobCase sourceJobCase)
    {
        var replay = new ReplayHarness
        {
            Clock = sourceJobCase == SourceJobCase.ExpiredKey ? new ShiftedClock(TimeSpan.FromHours(2)) : TimeProvider.System,
            RecognizedScopes = sourceJobCase == SourceJobCase.ScopesWithoutRead ? [OperatorScopeCatalog.Create] : null,
        };
        var proposer = sourceJobCase switch
        {
            SourceJobCase.CredentialWithoutStoredGrants => ReplayHarness.OidcAgent,
            SourceJobCase.KeyWithoutReadGrant => await replay.CreateAgentKeyAsync(["agent"]),
            SourceJobCase.LayerWriteKeyWithAdminReadGrant => await replay.CreateAgentKeyAsync(["agent", AdminApiKeyPermission.OpsPropose, "write:agent-service/0", "admin:read"]),
            _ => await replay.CreateAgentKeyAsync(["admin:write", "agent"]),
        };
        if (sourceJobCase == SourceJobCase.RevokedKey)
        {
            await replay.RevokeKeyAsync(proposer);
        }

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

    [UnitTheory]
    [SecurityTest]
    [InlineData("append", OperatorScopeCatalog.Update)]
    [InlineData("replace", OperatorScopeCatalog.Delete)]
    public async Task IngestDatasetReplay_WithMatchingLoadModeScope_PermitsReplay(
        string loadMode,
        string grantedScope)
    {
        var replay = new ReplayHarness
        {
            Execution = AgentApprovalRule.Decision,
            RecognizedScopes = [grantedScope],
        };
        var tool = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance);

        var run = () => replay.RunToolAsync(ReplayHarness.OidcAgent, tool, $$"""{"loadMode":"{{loadMode}}"}""");

        await run.Should().NotThrowAsync();
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("append", OperatorScopeCatalog.Create)]
    [InlineData("replace", OperatorScopeCatalog.Create)]
    [InlineData("replace", OperatorScopeCatalog.Update)]
    public async Task IngestDatasetReplay_WithInsufficientLoadModeScope_RefusesReplay(
        string loadMode,
        string grantedScope)
    {
        var replay = new ReplayHarness
        {
            Execution = AgentApprovalRule.Decision,
            RecognizedScopes = [grantedScope],
        };
        var tool = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance);

        var run = () => replay.RunToolAsync(ReplayHarness.OidcAgent, tool, $$"""{"loadMode":"{{loadMode}}"}""");

        await run.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*outside the scopes*");
    }

    [UnitTest]
    [SecurityTest]
    public async Task IngestDatasetReplay_CeilingAllowingOnlyStagedImport_RefusesReplaceMode()
    {
        var ceilingStore = Substitute.For<IAgentAuthorityStore>();
        ceilingStore.GetAsync("tenant-a", ReplayHarness.OidcAgent, Arg.Any<CancellationToken>())
            .Returns(new AgentAuthorityCeiling
            {
                TenantId = "tenant-a",
                PrincipalId = ReplayHarness.OidcAgent,
                Enabled = true,
                AllowedOperationIds = [StagedImportOperation.ImportOperationId],
                MaximumBlastRadius = OperationBlastRadiusClass.ResourceScope,
                MaximumSideEffect = OperationSideEffectClass.MutatesData,
            });
        var replay = new ReplayHarness
        {
            Execution = AgentApprovalRule.Decision,
            RecognizedScopes = [OperatorScopeCatalog.Full],
            AuthorityStore = ceilingStore,
        };
        var tool = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance);

        var run = () => replay.RunToolAsync(ReplayHarness.OidcAgent, tool, """{"loadMode":"replace"}""");

        await run.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage($"*{StagedImportOperation.ReplaceOperationId}*authority ceiling*");
    }

    private sealed class ReplayHarness
    {
        public const string JobId = "job-1";

        public const string OidcAgent = "adminsession:subject:https%3A%2F%2Fidentity.example.test:agent";

        private const string Tenant = "tenant-a";

        private readonly InMemoryAdminApiKeyStore _keys = new();

        private readonly IExecutionJobStore _jobs = Substitute.For<IExecutionJobStore>();

        public PolicyDecision Execution { get; init; } = PolicyDecision.Allowed;

        public TimeProvider Clock { get; init; } = TimeProvider.System;

        public IReadOnlyList<string>? RecognizedScopes { get; init; }

        public IAgentAuthorityStore? AuthorityStore { get; init; }

        public async Task<string> CreateAgentKeyAsync(IReadOnlyList<string> permissions)
        {
            var key = await _keys.CreateAsync("replay-agent", permissions, DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
            return $"apikey:api-key:{key.Record.Id:D}";
        }

        public async Task RevokeKeyAsync(string actor)
        {
            OperationProposerApiKeyAuthority.TryGetKeyId(actor, out var id).Should().BeTrue();
            await _keys.RevokeAsync(id, CancellationToken.None);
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

        public Task RunAsync(string proposerId, string? sourceJobId)
            => RunToolAsync(proposerId, new ImportTool(sourceJobId), "{}");

        public async Task RunToolAsync(string proposerId, IMcpApprovedReplayTool tool, string arguments)
        {
            var policy = CreatePolicy();
            var collection = new ServiceCollection()
                .AddSingleton(CreateCatalog())
                .AddSingleton(policy)
                .AddSingleton(_jobs)
                .AddSingleton(new OperationProposerApiKeyAuthority(Clock, _keys));
            if (AuthorityStore is not null)
            {
                collection.AddSingleton(AuthorityStore);
            }

            await using var services = collection.BuildServiceProvider();
            var proposer = new OperationPolicyContext
            {
                PrincipalId = proposerId,
                Roles = [AgentApprovalRule.AgentRole],
                TenantId = Tenant,
                ScopeGoverned = RecognizedScopes is not null,
                RecognizedScopes = RecognizedScopes ?? [],
            };

            await new AgentToolCallReplayAuthority(services, proposer).EnsurePermittedAsync(
                new ApprovedToolCall(tool, arguments, new OperationApprovalCoverage("proposal-1", "opinst-1", "plan-hash")), CancellationToken.None);
        }

        private IOperationPolicyDecisionPoint CreatePolicy()
        {
            var policy = Substitute.For<IOperationPolicyDecisionPoint>();
            policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Is<OperationRequest>(request => !request.DryRun),
                Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>()).Returns(Execution);
            policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Is<OperationRequest>(request => request.DryRun),
                Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>()).Returns(PolicyDecision.Allowed);
            return policy;
        }

        private static IOperationCatalog CreateCatalog()
        {
            var stagedDescriptors = StagedImportOperation.BuildDescriptors()
                .OfType<OperationDescriptor>()
                .ToDictionary(descriptor => descriptor.OperationId, StringComparer.Ordinal);
            var catalog = Substitute.For<IOperationCatalog>();
            catalog.GetDescriptorAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var id = call.Arg<string>();
                    return stagedDescriptors.TryGetValue(id, out var known)
                        ? known
                        : id is StagedImportOperation.AppendOperationId or StagedImportOperation.ReplaceOperationId
                            ? null
                            : AgentToolCallOperation.BuildDescriptor() with { OperationId = id };
                });
            return catalog;
        }
    }

    private sealed class ShiftedClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
    }

    private sealed class ImportTool(string? sourceJobId) : IMcpApprovedReplayTool
    {
        public string Name => "honua_test_import";

        public string WorkflowFamily => "test";

        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

        public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.DatasetImport];

        public string? SourceJobId(JsonElement arguments) => sourceJobId;

        public McpProposalDescription DescribeProposal(JsonElement arguments) => throw new NotSupportedException();

        public McpToolDescriptor Describe() => throw new NotSupportedException();

        public Task<McpToolsCallResult> InvokeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<McpToolsCallResult> ProposeAsync(HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
