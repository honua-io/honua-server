// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Protocols.SensorThings.Services;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Protocols.SensorThings;

internal static partial class SensorThingsEndpoints
{

    private static RouteHandlerBuilder ConfigureNavigation(RouteHandlerBuilder builder, string name) =>
        builder
            .AddEndpointFilter(EnforceReadAccessAsync)
            .WithDisplayName($"STA {name} Navigation")
            .WithName($"Sta{name}Navigation")
            .WithSummary("Get related SensorThings entities")
            .WithTags("SensorThings")
            .Produces(200, contentType: "application/json")
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(501);

}
