// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server;

public static partial class EndpointRegistry
{
    private static IReadOnlyList<EndpointDefinition> RoutingEndpoints =>
    [
        new("GET", "/api/v1/routing"),
        new("POST", "/api/v1/routing/route"),
        new("POST", "/api/v1/routing/travel-time-areas"),
    ];
}
