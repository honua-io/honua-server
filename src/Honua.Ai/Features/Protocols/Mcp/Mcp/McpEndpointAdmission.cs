// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Infrastructure.Middleware;

namespace Honua.Ai.Protocols.Mcp;

internal readonly record struct McpCancelTarget
{
    public required McpSessionManager Sessions { get; init; }

    public required string SessionId { get; init; }

    public required string PrincipalKey { get; init; }

    public required JsonElement RequestId { get; init; }
}

internal static class McpEndpointAdmission
{
    public static bool IsRequestStoreFailure(Exception exception)
        => exception is System.Data.Common.DbException
            or TimeoutException
            or OperationCanceledException
            or JsonException
            or ObjectDisposedException;

    public static McpJsonRpcError MapAdmissionRejection(McpRequestState state) => state switch
    {
        McpRequestState.Duplicate => McpErrorMapper.InvalidRequest("A request with this id is already active in this session."),
        McpRequestState.Capacity => McpErrorMapper.RequestCapacityReached(),
        _ => McpErrorMapper.SessionEnded(),
    };

    public static async Task TryCancelRequestAsync(
        HttpContext context,
        McpCancelTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            await target.Sessions.CancelRequestAsync(target.SessionId, target.PrincipalKey, target.RequestId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsRequestStoreFailure(ex))
        {
            LogSessionStoreUnavailable(context, "request-cancel", ex);
        }
    }

    public static void LogSessionStoreUnavailable(HttpContext context, string operation, Exception exception)
    {
        var logger = context.RequestServices?.GetService<ILoggerFactory>()
            ?.CreateLogger("Honua.Ai.Protocols.Mcp.McpEndpointExtensions");
        if (logger is not null)
        {
            McpLog.SessionStoreUnavailable(logger, operation, exception);
        }
    }

    public static void RecordServerErrorIfPresent(HttpContext context, McpJsonRpcResponse response)
    {
        if (McpErrorMapper.ResolveServerErrorStatusCode(response) is { } serverStatus)
        {
            ServedOutcome.RecordError(context, serverStatus, serverStatus);
        }
    }

    public static void RecordBatchServerErrorIfPresent(HttpContext context, List<McpJsonRpcResponse> responses)
    {
        int? recorded = null;
        foreach (var response in responses)
        {
            if (McpErrorMapper.ResolveServerErrorStatusCode(response) is not { } status)
            {
                continue;
            }

            if (recorded is null || status == StatusCodes.Status500InternalServerError)
            {
                recorded = status;
            }
        }

        if (recorded is { } serverStatus)
        {
            ServedOutcome.RecordError(context, serverStatus, serverStatus);
        }
    }
}
