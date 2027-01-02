// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Models;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp;

// Opt-in transport admission guard ensuring authenticated MCP callers present a credential issued
// for an agent rather than a person's own credential. Anonymous discovery remains governed by
// McpOptions.RequireAuthForDiscovery.
internal static class McpAgentCredentialAdmission
{
    internal const string RefusalMessage =
        "MCP clients authenticate with a credential issued for an agent: an API key created with kind \"agent\", "
        + "or a token issued to an agent client. A person's own credential is not accepted here.";

    public static async ValueTask<object?> RequireAgentCredentialAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        if (IsAdmitted(context.HttpContext))
        {
            return await next(context).ConfigureAwait(false);
        }

        var response = new McpJsonRpcResponse
        {
            Id = McpEndpointExtensions.JsonNullId,
            Error = McpFailureTrace.AddRequestId(
                McpErrorMapper.Map(new GeoprocessingAuthorizationException(requiresAuthentication: false, RefusalMessage)),
                context.HttpContext),
        };
        return Results.Json(response, McpJsonContext.Default.McpJsonRpcResponse, statusCode: StatusCodes.Status403Forbidden);
    }

    internal static bool IsAdmitted(HttpContext context)
        => context.User.Identities.All(static identity => !identity.IsAuthenticated)
            || !context.RequestServices.GetRequiredService<IOptions<McpOptions>>().Value.RequireAgentCredential
            || AgentPrincipal.IsAgentCredential(context);
}
