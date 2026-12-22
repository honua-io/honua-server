// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Security;

// Marks a route that accepts edit-sized bodies from signed-in callers while its handler, not routing,
// authorizes the caller. The handler may read the body before it knows whether the caller may write, so
// an anonymous caller is held to the read-only body ceiling and the pre-auth form cap after authentication.
// Before authentication, the search for a form-body token stops at that same read-only ceiling.
internal sealed class HandlerAuthorizedEndpointMetadata
{
    private HandlerAuthorizedEndpointMetadata()
    {
    }

    public static HandlerAuthorizedEndpointMetadata Instance { get; } = new();
}
