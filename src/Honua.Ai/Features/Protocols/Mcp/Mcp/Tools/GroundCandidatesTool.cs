// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Grounding.Abstractions;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Grounding;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Mrtr;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class GroundCandidatesTool : IMcpTool, IMcpInputRequiredTool
{
    public const string ToolName = "honua_ground_candidates";

    private static readonly JsonElement InputSchemaElement = GroundingToolSchemas.GroundCandidatesArgumentSchema;

    private readonly IGroundingService _groundingService;
    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<GroundCandidatesTool> _logger;

    public GroundCandidatesTool(
        IGroundingService groundingService,
        IGeoprocessingJobService jobService,
        ILogger<GroundCandidatesTool> logger)
    {
        _groundingService = groundingService;
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public bool Resumes(McpRequestStateKind kind) => kind == McpRequestStateKind.Clarification;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Planning;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Ground candidates",
        Description = "Routing: an analysis GOAL -> workflow family + candidate datasets/processes + a draft intent; use it to explore what is possible before planning. Grounds a natural-language goal to a workflow family, ranked catalog candidates, a draft intent, and an optional clarification envelope. When it returns a clarification envelope, answer it with honua_clarify_intent (carrying the returned intentId).",
        InputSchema = InputSchemaElement,
        OutputSchema = McpToolOutputSchemas.GroundingOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Ground candidates")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GroundCandidates");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Catalog, OperatorOperation.Discover, cancellationToken)
            .ConfigureAwait(false);

        var argument = McpToolHelpers.ParseArguments(arguments, GroundingJsonContext.Default.McpGroundCandidatesArgument);
        var continuation = ClarificationContinuation.Begin(httpContext, ClarificationContinuation.FromGround(argument));
        var request = continuation.Request ?? GroundingToolMapper.ToDomain(argument);

        var result = await _groundingService.GroundAsync(request, principal, cancellationToken).ConfigureAwait(false);
        var output = GroundingToolMapper.ToWire(result);

        // When the calling session advertised the MCP
        // elicitation capability, project the clarification envelope onto a native
        // elicitation request; otherwise the envelope is left intact (fallback).
        ClarificationElicitationMapper.ProjectOntoOutput(
            output,
            result.Clarification,
            ClarificationElicitationMapper.ClientSupportsElicitation(httpContext));

        McpTelemetry.RecordGroundingResult(
            engine: result.Engine,
            workflowFamily: result.WorkflowFamily.Value.ToString(),
            clarified: result.Clarification is not null);

        return continuation.NextInput(result.Clarification)
            ?? McpToolHelpers.SuccessResult(output, GroundingJsonContext.Default.McpGroundingOutput);
    }
}
