// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.RateLimiting;
using Honua.Infrastructure.Security;

namespace Honua.Infrastructure.Middleware;

internal sealed class WorkCallerMiddleware(RequestDelegate next)
{
    private const string Unidentified = "unidentified";

    public async Task InvokeAsync(HttpContext context)
    {
        using var caller = WorkCaller.Begin(Resolve(context));
        await next(context).ConfigureAwait(false);
    }

    internal static WorkCaller Resolve(HttpContext context)
        => context.User.Identities.Any(static identity => identity.IsAuthenticated)
            ? new WorkCaller(OwnerIdentityScope.TryResolvePrincipalBindingKey(context.User) ?? Unidentified, IsSignedIn: true)
            : new WorkCaller(ClientAddressPartition.From(context.Connection.RemoteIpAddress) ?? Unidentified, IsSignedIn: false);
}
