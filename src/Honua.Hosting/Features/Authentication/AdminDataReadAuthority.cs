// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

internal static class AdminDataReadAuthority
{
    internal const string RefusalMessage =
        "This response carries feature data, so it requires full administrator access. An admin:read or admin:approve grant covers status and configuration.";

    // A full administrator's view carries feature content and file links. Other callers read layers through their read grants.
    internal static bool CoversEveryLayer(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return CoversEveryLayer(context.User, context.RequestServices);
    }

    internal static bool CoversEveryLayer(ClaimsPrincipal caller, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(services);
        var options = services.GetService<IOptions<RbacOptions>>()?.Value ?? new RbacOptions();
        return !LayerScopedWriteKey.IsScopeGovernedPrincipal(caller)
            && ServiceDataEditorAuthorization.IsFullAdmin(caller, options, services);
    }

    internal static IResult? RequireEveryLayer(HttpContext context)
        => CoversEveryLayer(context)
            ? null
            : ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status403Forbidden, RefusalMessage);
}
