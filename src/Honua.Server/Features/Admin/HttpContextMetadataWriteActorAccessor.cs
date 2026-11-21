// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Admin;

internal sealed class HttpContextMetadataWriteActorAccessor(IHttpContextAccessor httpContextAccessor)
    : IMetadataWriteActorAccessor
{
    public string? GetCurrentActor()
    {
        var user = httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return CanonicalSecurityActor.Resolve(user)?.ActorId ?? user.Identity.Name;
    }
}
