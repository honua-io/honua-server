// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.SensorThings;

internal static partial class SensorThingsEndpoints
{
    // Declarative endpoint filter applied to all SensorThings read routes so read
    // authorization and tenant schema isolation are enforced by the routing pipeline
    // rather than by per-handler caller discipline alone.
    private static ValueTask<object?> EnforceReadAccessAsync(
        EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        if (RequireReadAccess(invocation.HttpContext) is { } denied)
        {
            return ValueTask.FromResult<object?>(denied);
        }

        return next(invocation);
    }

    // Sensing entities carry no access policy of their own, so a read is admitted the way an
    // observation subscription is: a signed-in caller inside a resolved tenant scope. A deployment
    // that publishes its sensing data openly opts in explicitly.
    private static IResult? RequireReadAccess(HttpContext context)
    {
        if (!SensorThingsTenantScope.HasSchemaIsolation(context))
        {
            return StandardErrorHelpers.CreateForbidden(context, SensorThingsTenantScope.SchemaIsolationRequiredMessage);
        }

        if (context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(SensorThingsOptions.AllowAnonymousReadsPath))
        {
            return null;
        }

        var denied = AccessPolicyHelpers.RequireAccess(context, layerPolicy: null, servicePolicy: null, AccessScope.Read);
        if (denied is not null)
        {
            return denied;
        }

        return SensorThingsTenantScope.IsResolved(context)
            ? null
            : StandardErrorHelpers.CreateForbidden(context, SensorThingsTenantScope.UnresolvedMessage);
    }

    // Matches ConfigureCoreWrite / ConfigureWriteAuthorization: apply declarative routing-level
    // auth while keeping EnforceReadAccessAsync for schema isolation, AccessScope.Read, and
    // resolved tenant scope checks.
    private static void ConfigureReadAuthorization(RouteHandlerBuilder route, IEndpointRouteBuilder endpoints)
    {
        if (endpoints.ServiceProvider.GetRequiredService<IConfiguration>().GetValue<bool>(SensorThingsOptions.AllowAnonymousReadsPath))
        {
            route.AllowAnonymous();
        }
        else
        {
            route.RequireAuthorization();
        }
    }

    private static IResult? RequireWriteTenantIsolation(HttpContext context) =>
        SensorThingsTenantScope.HasSchemaIsolation(context)
            ? null
            : StandardErrorHelpers.CreateForbidden(context, SensorThingsTenantScope.SchemaIsolationRequiredMessage);
}
