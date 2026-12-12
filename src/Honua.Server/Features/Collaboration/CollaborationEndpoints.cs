// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Features.Collaboration.FeatureLocks;

namespace Honua.Server.Features.Collaboration;

internal static class CollaborationEndpoints
{
    public static void MapCollaborationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapFeatureLockEndpoints();
    }
}
