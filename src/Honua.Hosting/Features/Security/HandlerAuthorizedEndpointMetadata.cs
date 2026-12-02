// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Security;

// Marks endpoints marked AllowAnonymous for audit visibility whose handlers enforce caller
// authentication before reading bodies, so pre-auth form-body caps still apply to unauthenticated
// requests.
internal sealed class HandlerAuthorizedEndpointMetadata
{
    private HandlerAuthorizedEndpointMetadata()
    {
    }

    public static HandlerAuthorizedEndpointMetadata Instance { get; } = new();
}
