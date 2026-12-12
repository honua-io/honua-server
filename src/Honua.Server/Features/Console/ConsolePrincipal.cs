// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Console;

internal static class ConsolePrincipal
{
    public static string? ResolveStableActorId(ClaimsPrincipal principal)
        => ConsoleActorIdentity.ResolveStableActorId(principal);

    public static string? ResolveActorId(ClaimsPrincipal principal)
        => ConsoleActorIdentity.ResolveActorId(principal);
}
