// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class ListImportsTool(ILogger<ListImportsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_list_imports";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "List imports",
        Description =
            "Read-only list of durable file import jobs visible to the caller, newest first, with status filtering and cursor paging.",
        InputSchema = McpOperatorReadSchemas.ListImportsInputSchema,
        OutputSchema = McpOperatorReadSchemas.ListImportsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("List imports")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListImports");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(arguments, McpOperatorReadJsonContext.Default.McpListImportsArgument);
        var payload = await httpContext.RequestServices
            .GetRequiredService<IMcpOperatorReadService>()
            .ListImportsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "File imports returned in structuredContent.");
    }
}

internal sealed class GetImportReportTool(ILogger<GetImportReportTool> logger) : IMcpTool
{
    public const string ToolName = "honua_get_import_report";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Get import report",
        Description =
            "Read-only import report summary and paged rejected or repaired row reasons for a file import visible to the caller.",
        InputSchema = McpOperatorReadSchemas.GetImportReportInputSchema,
        OutputSchema = McpOperatorReadSchemas.GetImportReportOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Get import report")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetImportReport");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseArguments(arguments, McpOperatorReadJsonContext.Default.McpGetImportReportArgument);
        var payload = await httpContext.RequestServices
            .GetRequiredService<IMcpOperatorReadService>()
            .GetImportReportAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Import report returned in structuredContent.");
    }
}

internal sealed class ListProposalsTool(ILogger<ListProposalsTool> logger) : IMcpTool
{
    public const string ToolName = "honua_list_proposals";

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "List proposals",
        Description =
            "Read-only list of operation proposals visible to the caller: active ones, including those waiting for approval, or recently ended ones when status names an ended status such as Failed.",
        InputSchema = McpOperatorReadSchemas.ListProposalsInputSchema,
        OutputSchema = McpOperatorReadSchemas.ListProposalsOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("List proposals")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListProposals");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseOptionalArguments(arguments, McpOperatorReadJsonContext.Default.McpListProposalsArgument);
        var payload = await httpContext.RequestServices
            .GetRequiredService<IMcpOperatorReadService>()
            .ListProposalsAsync(principal, argument, cancellationToken)
            .ConfigureAwait(false);

        return McpToolHelpers.SuccessJsonElement(
            payload,
            static _ => "Active proposals returned in structuredContent.");
    }
}
