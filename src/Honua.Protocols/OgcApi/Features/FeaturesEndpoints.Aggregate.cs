// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Features;

internal static partial class FeaturesEndpoints
{
    // Anonymous like the items read it summarises; layer access, row filters and field masks
    // apply to every figure through the shared feature reader.
    public static IEndpointRouteBuilder MapAggregateEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/ogc/features/collections/{collectionId}/aggregate", HandleAggregate)
            .WithDisplayName("OGC API Features Aggregate")
            .WithName("ItemsAggregate")
            .WithSummary("Compute named figures over a collection")
            .WithDescription(
                "Computes counts, sums, means, minimums, maximums, distinct values, grouped counts and "
                + "histograms over the features that match the items filter, bbox and datetime, and returns "
                + "each figure by name. A figure that cannot be computed is reported on its own.")
            .WithTags("OGC API Features")
            .Accepts<AggregateRequest>(MediaTypes.Json)
            .Produces<AggregateResponse>(200, MediaTypes.Json)
            .Produces(400)
            .Produces(404)
            .Produces(415)
            .AllowAnonymous();

        return endpoints;
    }

    private static async Task<IResult> HandleAggregate(
        string collectionId,
        HttpContext context,
        OgcFeaturesQueryHandler queryHandler)
    {
        if (!TryRequireTenantContext(context, out var tenantError))
        {
            return tenantError!;
        }

        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        return await queryHandler.HandleAggregateAsync(collectionId, context, cancellationToken);
    }
}
