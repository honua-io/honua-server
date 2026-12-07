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

internal sealed class ClarifyIntentTool : IMcpTool, IMcpInputRequiredTool
{
    public const string ToolName = "honua_clarify_intent";

    private static readonly JsonElement InputSchemaElement = GroundingToolSchemas.ClarifyIntentArgumentSchema;

    private readonly IGroundingService _groundingService;
    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<ClarifyIntentTool> _logger;

    public ClarifyIntentTool(
        IGroundingService groundingService,
        IGeoprocessingJobService jobService,
        ILogger<ClarifyIntentTool> logger)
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
        Title = "Clarify intent",
        Description = "Routing: continue a honua_ground_candidates conversation — the required intentId comes from that tool's response. Continues a grounding pass with operator clarification answers; returns an updated draft intent and (if ambiguity remains) another clarification envelope.",
        InputSchema = InputSchemaElement,
        OutputSchema = McpToolOutputSchemas.GroundingOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Clarify intent")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ClarifyIntent");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        // Clarification is the continuation of the grounding pass and delegates
        // to the same IGroundingService.GroundAsync flow, so the gate must match
        // honua_ground_candidates — otherwise callers can start grounding but be
        // blocked from answering their own clarification envelope.
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Catalog, OperatorOperation.Discover, cancellationToken)
            .ConfigureAwait(false);

        var argument = McpToolHelpers.ParseArguments(arguments, GroundingJsonContext.Default.McpClarifyIntentArgument);
        var continuation = ClarificationContinuation.Begin(httpContext, argument ?? new McpClarifyIntentArgument());
        var request = continuation.Request ?? GroundingToolMapper.ToDomain(argument);

        var result = await _groundingService.GroundAsync(request, principal, cancellationToken).ConfigureAwait(false);
        var output = GroundingToolMapper.ToWire(result);

        // When the calling session advertised the MCP
        // elicitation capability, project any residual clarification envelope onto
        // a native elicitation request; otherwise the envelope is left intact.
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
