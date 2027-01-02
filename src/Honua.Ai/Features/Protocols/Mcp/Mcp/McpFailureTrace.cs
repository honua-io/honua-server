// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http;

namespace Honua.Ai.Protocols.Mcp;

// Every error answer names the id that finds the matching log lines.
internal static class McpFailureTrace
{
    public static McpJsonRpcError AddTo(McpJsonRpcError error, Exception exception, HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(exception);
        if (error.Data is { Code: McpErrorMapper.Codes.Internal } data)
        {
            data.ExceptionType = FailureText.KindOf(exception);
        }

        return AddRequestId(error, httpContext);
    }

    public static McpJsonRpcError AddRequestId(McpJsonRpcError error, HttpContext httpContext)
        => McpErrorMapper.WithCorrelationId(error, AuditContextResolver.ResolveCorrelationId(httpContext));
}
