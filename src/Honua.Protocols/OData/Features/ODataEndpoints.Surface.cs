// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.OData;

internal static partial class ODataEndpoints
{
    public static IEndpointRouteBuilder MapODataSurface(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGroup(string.Empty)
            .AddEndpointFilter(ODataRouteErrors.RefuseNonJsonAcceptOnReadsAsync)
            .MapODataEndpoints();
        endpoints.MapFallback(ODataRouteErrors.UnmatchedRoutePattern, ODataRouteErrors.HandleUnmatchedRoute)
            .ExcludeFromDescription();
        return endpoints;
    }
}
