// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class OpsHealthTool(ILogger<OpsHealthTool> logger) : IMcpTool
{
    public const string ToolName = "honua_ops_health";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Ops health",
        Description =
            "Health of the server itself: health checks, serving latency, the job queue, alert delivery, the release, and the database and cache. "
            + $"It reads no layer, so a healthy answer does not show that layers work. To know that a layer answers, read a feature with {QueryFeaturesTool.ToolName}.",
        InputSchema = McpOpsObservabilitySchemas.OpsHealthInputSchema,
        OutputSchema = McpOpsObservabilitySchemas.OpsHealthOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Ops health")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetOpsHealth");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);
        McpToolHelpers.EnsureNoArguments(arguments);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var payload = await ResolveReader(httpContext)
            .GetOpsHealthAsync(principal, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Ops health snapshot returned in structuredContent.");
    }

    private static IMcpOpsObservabilityReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpOpsObservabilityReader>();
}

internal sealed class OpsFindingsTool(ILogger<OpsFindingsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_ops_findings";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Ops findings",
        Description =
            "Problems the server has found in its own operation. They include a layer whose columns no longer match its table, "
            + "but no feature is read. Omit findingId to list active findings, or send findingId to read one. "
            + "Recommended actions are descriptive only and must be proposed separately.",
        InputSchema = McpOpsObservabilitySchemas.OpsFindingsInputSchema,
        OutputSchema = McpOpsObservabilitySchemas.OpsFindingsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Ops findings")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetOpsFindings");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(
            arguments,
            McpJsonContext.Default.McpOpsFindingsArgument);
        var payload = await ResolveReader(httpContext)
            .GetOpsFindingsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Ops findings returned in structuredContent.");
    }

    private static IMcpOpsObservabilityReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpOpsObservabilityReader>();
}

internal sealed class AlertEventsTool(ILogger<AlertEventsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_alert_events";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Alert events",
        Description =
            "Read-only deterministic alert-event query over GIS alert events and ops notifications. "
            + "An ops notification carries its title, body, whatToDo and the job, import or finding it is about "
            + "(jobId, findingId, attributes); layerId, objectId and triggerType are on GIS alerts only. deliveries lists each "
            + "channel with its status; it is absent when no channel was set up or the delivery record has expired. "
            + "Supports bounded pageSize, cursor, time range, severity, lifecycle, source, and rule filters.",
        InputSchema = McpOpsObservabilitySchemas.AlertEventsInputSchema,
        OutputSchema = McpOpsObservabilitySchemas.AlertEventsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Alert events")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListAlertEvents");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(
            arguments,
            McpJsonContext.Default.McpAlertEventsArgument);
        var payload = await ResolveReader(httpContext)
            .ListAlertEventsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Alert-event page returned in structuredContent.");
    }

    private static IMcpOpsObservabilityReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpOpsObservabilityReader>();
}

internal sealed class OperateEventsTool(ILogger<OperateEventsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_operate_events";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Operate events",
        Description =
            "Read-only deterministic fused Operate timeline query. Mirrors the admin operate-events GET "
            + "surface; detailsJson of an alert is its honua_alert_events item. Supports bounded pageSize plus kind, correlationId, operationId, releaseId, "
            + "and time-range filters.",
        InputSchema = McpOpsObservabilitySchemas.OperateEventsInputSchema,
        OutputSchema = McpOpsObservabilitySchemas.OperateEventsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Operate events")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListOperateEvents");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(
            arguments,
            McpJsonContext.Default.McpOperateEventsArgument);
        var payload = await ResolveReader(httpContext)
            .ListOperateEventsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Operate-event page returned in structuredContent.");
    }

    private static IMcpOpsObservabilityReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpOpsObservabilityReader>();
}

internal sealed class OpsEventsTool(ILogger<OpsEventsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_ops_events";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Stored operations events",
        Description =
            "Read-only list of the operations events this server received from its cloud, such as alarms, deployments and "
            + "database events, newest first. An event stays listed after its finding is closed, so use this to see "
            + "what happened, and honua_ops_findings to see what is still wrong. hasMore tells whether more pages "
            + "follow, keptSince how far back events are kept, and collecting whether this server receives events at all.",
        InputSchema = McpOpsObservabilitySchemas.OpsEventsInputSchema,
        OutputSchema = McpOpsObservabilitySchemas.OpsEventsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Stored operations events")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListOpsEvents");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(
            arguments,
            McpJsonContext.Default.McpOpsEventsArgument);
        var payload = await ResolveReader(httpContext)
            .ListOpsEventsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Stored operations events returned in structuredContent.");
    }

    private static IMcpOpsObservabilityReader ResolveReader(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<IMcpOpsObservabilityReader>();
}

internal sealed class OpsRecentErrorsTool(ILogger<OpsRecentErrorsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_ops_recent_errors";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Ops recent errors",
        Description =
            "Read-only bounded query over recent server errors and slow database queries behind the "
            + "operations read scope. Returns failing layer IDs, exception types, redacted messages, "
            + "and slow query timings (excluding SQL text). Supports optional kind, service, layerId, and pageSize filters.",
        InputSchema = McpOpsObservabilitySchemas.OpsRecentErrorsInputSchema,
        OutputSchema = McpOpsObservabilitySchemas.OpsRecentErrorsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Ops recent errors")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListRecentErrors");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(
            arguments,
            McpJsonContext.Default.McpOpsRecentErrorsArgument);
        var payload = await httpContext.RequestServices
            .GetRequiredService<IMcpOpsObservabilityReader>()
            .ListRecentErrorsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Recent server errors and slow queries returned in structuredContent.");
    }
}
