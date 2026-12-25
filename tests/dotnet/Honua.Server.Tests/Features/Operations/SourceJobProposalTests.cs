// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

// A call on a job is filed for approval only when its replay will be allowed to act on that job.
public sealed class SourceJobProposalTests
{
    private const string JobId = "job-1";
    private readonly IExecutionJobStore _jobs = Substitute.For<IExecutionJobStore>();
    private readonly IOperationInvoker _invoker = Substitute.For<IOperationInvoker>();
    private readonly InMemoryAdminApiKeyStore _keys = new();

    [UnitTheory]
    [SecurityTest]
    [InlineData(CancelJobTool.ToolName)]
    [InlineData(PublishResultTool.ToolName)]
    [InlineData(IngestJobArtifactTool.ToolName)]
    public async Task Propose_ForAJobAnotherKeySubmitted_IsRefusedAndFilesNothing(string toolName)
    {
        var caller = await CreateAgentAsync();
        RecordJobSubmittedBy("apikey:api-key:someone-else");

        var propose = () => ProposeAsync(toolName, caller);

        (await propose.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()).Which.Message
            .Should().StartWith("No proposal was filed").And.Contain(JobId);
        await _invoker.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default!, default);
    }

    [UnitTheory]
    [InlineData(CancelJobTool.ToolName)]
    [InlineData(PublishResultTool.ToolName)]
    [InlineData(IngestJobArtifactTool.ToolName)]
    public async Task Propose_ForTheCallersOwnJob_FilesTheProposal(string toolName)
    {
        var caller = await CreateAgentAsync();
        RecordJobSubmittedBy(McpAuthorizationHelper.ResolveActorId(caller)!);

        var result = await ProposeAsync(toolName, caller);

        result.StructuredContent!.Value.GetProperty("proposalId").GetString().Should().Be("proposal-1");
    }

    private Task<Honua.Ai.Protocols.Mcp.Models.McpToolsCallResult> ProposeAsync(string toolName, ClaimsPrincipal caller)
    {
        _invoker.SubmitAsync(default!, default!, default).ReturnsForAnyArgs(new OperationHandle
        {
            OperationInstanceId = "opinst-1",
            OperationId = McpApprovedToolCall.OperationId,
            CorrelationId = "corr-1",
            Status = OperationHandleStatus.RequiresApproval,
            ProposalId = "proposal-1",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        var services = new ServiceCollection()
            .AddSingleton(_jobs)
            .AddSingleton(_invoker)
            .AddSingleton(new OperationProposerApiKeyAuthority(TimeProvider.System, _keys))
            .AddScoped<IMcpSourceJobAccess, ProposerSourceJobAccess>()
            .BuildServiceProvider();
        return McpApprovedToolCall.ProposeAsync(
            new DefaultHttpContext { User = caller, RequestServices = services },
            new McpToolCallProposal { Tool = Tool(toolName), Arguments = Arguments(toolName), NextStep = "Read the proposal." },
            CancellationToken.None);
    }

    private static IMcpApprovedReplayTool Tool(string toolName)
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        return toolName switch
        {
            CancelJobTool.ToolName => new CancelJobTool(jobs, NullLogger<CancelJobTool>.Instance),
            PublishResultTool.ToolName => new PublishResultTool(jobs, NullLogger<PublishResultTool>.Instance),
            _ => new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
        };
    }

    private static JsonElement Arguments(string toolName)
        => JsonSerializer.SerializeToElement(new Dictionary<string, string>
        {
            [toolName == PublishResultTool.ToolName ? "sourceId" : "jobId"] = JobId,
        });

    private async Task<ClaimsPrincipal> CreateAgentAsync()
    {
        var key = await _keys.CreateAsync("agent", ["admin:write", "agent"], DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("api_key_id", key.Record.Id.ToString("D"))], "ApiKey"));
    }

    private void RecordJobSubmittedBy(string actor)
        => _jobs.GetAsync(JobId, Arg.Any<CancellationToken>()).Returns(new ExecutionJobRecord
        {
            OperationId = JobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "source",
            },
            Audit = new OperationAuditInfo
            {
                RequestedBy = actor,
                SubmitterSecurityContext = new JobSecurityContext(actor, null, []) { OwnerActorId = actor },
            },
        });
}
