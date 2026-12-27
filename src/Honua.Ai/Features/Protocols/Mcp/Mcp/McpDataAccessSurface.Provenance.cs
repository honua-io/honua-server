// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Provenance;

namespace Honua.Ai.Protocols.Mcp;

internal sealed partial class McpDataAccessSurface
{
    private static async Task<McpToolsCallResult> InvokeWithProvenanceAsync(
        HttpContext httpContext,
        McpGatedToolCall call,
        CancellationToken cancellationToken)
    {
        using var provenanceScope = McpProvenanceScope.Begin(httpContext);
        var result = await McpCentralApprovalGate
            .InvokeAsync(httpContext, call, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsError && provenanceScope.HasData)
        {
            result = await McpProvenanceEnricher.EnrichAsync(
                    httpContext,
                    new McpProvenanceEnrichRequest { ToolName = call.Tool.Name, Result = result, Scope = provenanceScope },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }
}
