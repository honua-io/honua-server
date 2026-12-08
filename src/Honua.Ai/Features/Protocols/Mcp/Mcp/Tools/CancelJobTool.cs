// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class CancelJobTool : IMcpApprovedReplayTool
{
    public const string ToolName = "honua_cancel_job";

    internal const string AgentApprovalPolicyRef = "operator.agent.job-cancel";

    internal const string AgentApprovalGuidance =
        "Agent job cancellation is destructive and requires one human approval in every edition; the call files that proposal.";

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<CancelJobTool> _logger;

    public CancelJobTool(IGeoprocessingJobService jobService, ILogger<CancelJobTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.JobControl];

    public string? SourceJobId(JsonElement arguments) => McpApprovedToolCall.StringArgument(arguments, "jobId");

    public McpProposalDescription DescribeProposal(JsonElement arguments)
        => new(OperationClass.Geoprocess, $"Cancel job {ApprovalSummaryText.Quote(SourceJobId(arguments))}.");

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

    public McpToolApprovalPolicy? ApprovalPolicy => new(AgentApprovalPolicyRef, AgentApprovalGuidance);

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Cancel job",
        Description = "Propose cancelling one of your in-flight geoprocessing jobs. The call returns a proposalId "
            + "(status AwaitingApproval); the job keeps running until one person approves the cancellation in Console Approvals. "
            + "Read honua://proposals/{proposalId} until it is resolved, then honua://jobs/{jobId} for the job's final status.",
        InputSchema = McpToolSchemas.CancelJobArgumentSchema,
        OutputSchema = McpToolOutputSchemas.CancelJobOutputSchema,
        // Write tool: destructive because it tears down in-flight execution;
        // idempotent because cancelling an already-cancelled job is a no-op.
        Annotations = McpToolAnnotationSets.Write("Cancel job", destructive: true, idempotent: true)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("CancelJob");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var jobId = ParseJobId(arguments);
        if (McpApprovedToolCall.IsApprovedReplay(httpContext))
        {
            await _jobService.CancelApprovedJobAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _jobService.CancelJobAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
        }

        var output = new McpCancelJobOutput
        {
            JobId = jobId,
            Status = "cancellation_requested",
            CancellationRequested = true
        };

        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpCancelJobOutput);
    }

    public async Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ProposeCancelJob");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var jobId = ParseJobId(arguments);
        var job = await _jobService.GetJobAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
        if (job.Status.IsTerminal())
        {
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' is in terminal state '{job.Status}' and cannot be cancelled.");
        }

        return await McpApprovedToolCall.ProposeAsync(
            httpContext,
            new McpToolCallProposal
            {
                Tool = this,
                Arguments = arguments,
                NextStep = $"Read the proposal until it is Succeeded, then {McpResourceUris.JobUri(jobId)} until the job reports Cancelled.",
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static string ParseJobId(JsonElement? arguments)
    {
        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpCancelJobArgument);
        return string.IsNullOrWhiteSpace(argument.JobId)
            ? throw new GeoprocessingValidationException("jobId is required.")
            : argument.JobId;
    }
}
