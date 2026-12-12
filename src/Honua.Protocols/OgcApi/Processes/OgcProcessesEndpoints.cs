// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Helpers;

namespace Honua.Protocols.Ogc.Api.Processes;

internal static partial class OgcProcessesEndpoints
{
    public static IEndpointRouteBuilder MapOgcProcessesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapOgcProcessesCoreEndpoints();
        endpoints.MapOgcProcessesProcessEndpoints();
        endpoints.MapOgcProcessesJobEndpoints();
        endpoints.MapUnmatchedRouteErrors("/ogc/processes");

        return endpoints;
    }
}
