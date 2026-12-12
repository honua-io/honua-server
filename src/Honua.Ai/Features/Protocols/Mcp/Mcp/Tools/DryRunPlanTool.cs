// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class DryRunPlanTool : IMcpTool
{
    public const string ToolName = "honua_dry_run_plan";

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<DryRunPlanTool> _logger;

    public DryRunPlanTool(IGeoprocessingJobService jobService, ILogger<DryRunPlanTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Planning;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Dry-run plan",
        Description = "Estimate estimatedDurationSeconds, estimatedArtifacts, and sideEffects without executing. Use honua_validate_plan for structural and policy checks.",
        InputSchema = McpToolSchemas.PlanArgumentSchema,
        OutputSchema = McpToolOutputSchemas.DryRunOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Dry-run plan")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("DryRunPlan");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Process, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpPlanArgument);
        var plan = McpToolHelpers.ToDomainPlan(argument.Plan);
        var result = _jobService.DryRunPlan(plan, principal);

        var output = new McpDryRunOutput
        {
            EstimatedDurationSeconds = result.EstimatedDurationSeconds,
            DurationEstimateAvailable = result.DurationEstimateAvailable,
            EstimatedArtifacts = result.EstimatedArtifacts.Select(a => a.ToString()).ToList(),
            SideEffects = result.SideEffects,
            EstimatedTiles = result.EstimatedTiles,
            EstimatedGpuMinutes = result.EstimatedGpuMinutes,
            RequiresHeavyOperationConfirmation = result.RequiresHeavyOperationConfirmation ? true : null,
            SelectedRuntime = result.SelectedRuntime,
            RoutingReason = result.RoutingReason,
        };

        var callResult = McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpDryRunOutput);
        return callResult;
    }
}
