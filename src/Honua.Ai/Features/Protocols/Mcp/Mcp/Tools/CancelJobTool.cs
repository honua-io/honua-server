// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class CancelJobTool : IMcpTool
{
    public const string ToolName = "honua_cancel_job";

    internal const string AgentApprovalPolicyRef = "operator.agent.job-cancel";

    internal const string AgentApprovalGuidance =
        "Agent job cancellation is destructive and requires one human approval in every edition. "
        + "File a governed proposal for human approval in Console Approvals. "
        + "Do not retry with another credential.";

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<CancelJobTool> _logger;

    public CancelJobTool(IGeoprocessingJobService jobService, ILogger<CancelJobTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

    public McpToolApprovalPolicy? ApprovalPolicy => new(AgentApprovalPolicyRef, AgentApprovalGuidance);

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Cancel job",
        Description = "Request cancellation of an in-flight geoprocessing job by identifier.",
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

        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpCancelJobArgument);
        if (string.IsNullOrWhiteSpace(argument.JobId))
        {
            throw new GeoprocessingValidationException("jobId is required.");
        }

        await _jobService
            .CancelJobAsync(argument.JobId, principal, cancellationToken)
            .ConfigureAwait(false);

        var output = new McpCancelJobOutput
        {
            JobId = argument.JobId,
            Status = "cancellation_requested",
            CancellationRequested = true
        };

        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpCancelJobOutput);
    }
}
