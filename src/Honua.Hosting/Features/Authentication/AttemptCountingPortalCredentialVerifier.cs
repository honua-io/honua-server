// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;

namespace Honua.Infrastructure.Authentication;

// Managed keys are verified before source-IP refusal; only unknown credentials and the fallback password comparison enter the attempt limiter.
internal sealed class AttemptCountingPortalCredentialVerifier(
    AdminPortalCredentialVerifier inner,
    AuthenticationAttemptGate gate,
    IHttpContextAccessor httpContextAccessor) : IPortalCredentialVerifier
{
    public Task<PortalCredentialPrincipal?> VerifyAsync(
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        var context = httpContextAccessor.HttpContext;
        gate.ReportUntrustedProxyIfPresent(context);
        return inner.VerifyAsync(
            new PortalCredentialAttempt(username, password, context?.Connection.RemoteIpAddress),
            gate,
            cancellationToken);
    }
}
