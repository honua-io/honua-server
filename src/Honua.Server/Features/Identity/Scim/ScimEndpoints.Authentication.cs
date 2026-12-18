// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Identity.Scim;

internal static partial class ScimEndpoints
{
    private static ValueTask<object?> RequireScimAuthentication(
        EndpointFilterInvocationContext invocationContext,
        EndpointFilterDelegate next)
    {
        var rejection = AuthenticateWithAttemptLimit(invocationContext.HttpContext);
        return rejection is null
            ? next(invocationContext)
            : ValueTask.FromResult<object?>(rejection);
    }

    private static IResult? AuthenticateWithAttemptLimit(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<IOptions<ScimProvisioningOptions>>().Value;
        // Validate the high-entropy SCIM bearer token before source-IP lockout refusal so failed
        // attempts from a shared source IP or proxy cannot lock out legitimate IdP provisioning.
        if (Authenticate(context, options))
        {
            return null;
        }

        var gate = context.RequestServices.GetRequiredService<AuthenticationAttemptGate>();
        gate.ReportUntrustedProxyIfPresent(context);
        using var attempt = gate.Begin(context.Connection.RemoteIpAddress, context.Request.Headers.Authorization.ToString());
        if (attempt.RetryAfter is { } retryAfter)
        {
            return TooManyAttemptsResponse.Create(context, retryAfter);
        }

        attempt.CountFailure();
        return Unauthorized();
    }
}
