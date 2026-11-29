// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Routing.Features.Routing;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Routing;

// Anonymous by design, like the routing compatibility solves: a drive-time area is a stateless
// computation over the deployment's road network, not a read of a published dataset. The
// entitlement, the request bounds and the shared solve-capacity limiter bound what one caller can ask.
internal static class TravelTimeAreaEndpoints
{
    internal const string EntitlementKey = "routing.solve";
    private const string IsochroneCapability = "isochrone";
    private const string MinutesLimitKind = "minutes";
    private const string MetersLimitKind = "meters";

    public static IEndpointRouteBuilder MapTravelTimeAreaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/routing")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Routing")
            .AllowAnonymous();

        group.MapGet("/", HandleDescribe)
            .WithDisplayName("Describe Routing Service")
            .WithName("RoutingDescription")
            .WithSummary("Describes what the built-in routing service computes for this caller, with its request limits.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<RoutingDescriptionResponse>(StatusCodes.Status200OK, "application/json");

        group.MapPost("/travel-time-areas", HandleSolve)
            .WithDisplayName("Solve Travel-Time Areas")
            .WithName("RoutingTravelTimeAreas")
            .WithSummary("Returns one polygon per time or distance limit: the area reachable over the road network from one origin.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Post]))
            .Accepts<TravelTimeAreasRequestBody>("application/json")
            .Produces<TravelTimeAreasResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return endpoints;
    }

    private static async Task<IResult> HandleDescribe(
        HttpContext context,
        [FromServices] TravelTimeAreaService travelTimeAreas,
        CancellationToken cancellationToken)
    {
        var description = await travelTimeAreas.DescribeAsync(cancellationToken).ConfigureAwait(false);
        var available = description.Available && LicenseGate.IsEntitlementActive(context.RequestServices, EntitlementKey);
        return Results.Json(
            new RoutingDescriptionResponse
            {
                Provider = description.Provider,
                Capabilities = available ? [IsochroneCapability] : [],
                TravelTimeAreas = new TravelTimeAreasDescription
                {
                    Available = available,
                    EntitlementKey = EntitlementKey,
                    TravelModes = [.. description.Capabilities.SupportedTravelModes],
                    LimitKinds = [.. description.Capabilities.SupportedServiceAreaImpedances.Select(LimitKind)],
                    MaxLimits = description.Limits.MaxLimits,
                    MaxMinutes = description.Limits.MaxMinutes,
                    MaxMeters = description.Limits.MaxMeters,
                },
            },
            TravelTimeAreaJsonContext.Default.RoutingDescriptionResponse);
    }

    private static async Task<IResult> HandleSolve(
        HttpContext context,
        [FromServices] TravelTimeAreaService travelTimeAreas,
        CancellationToken cancellationToken)
    {
        if (LicenseGate.RequireEntitlement(context, EntitlementKey, "Drive-time areas") is { } entitlementError)
        {
            return entitlementError;
        }

        var (request, requestError) = await ReadRequestAsync(context, cancellationToken).ConfigureAwait(false);
        if (requestError is not null)
        {
            return requestError;
        }

        try
        {
            var timeout = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var result = await travelTimeAreas.SolveAsync(request!, timeout).ConfigureAwait(false);
            return Results.Json(ToResponse(request!, result), TravelTimeAreaJsonContext.Default.TravelTimeAreasResponse);
        }
        catch (TravelTimeAreaRequestException invalid)
        {
            return StandardErrorHelpers.CreateBadRequest(context, invalid.Message);
        }
        catch (TravelTimeAreasUnavailableException unavailable)
        {
            return StandardErrorHelpers.CreateNotImplemented(context, unavailable.Message);
        }
        catch (RoutingSolveCapacityExceededException capacity)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(
                context, capacity.Message, RoutingSolveCapacityLimiter.RetryAfterSeconds);
        }
    }

    private static async Task<(TravelTimeAreaRequest? Request, IResult? Error)> ReadRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasJsonContentType())
        {
            return (null, StandardErrorHelpers.CreateUnsupportedMediaType(context, "The request body must be JSON."));
        }

        TravelTimeAreasRequestBody? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync(
                TravelTimeAreaJsonContext.Default.TravelTimeAreasRequestBody, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "The request body is not valid JSON."));
        }

        if (body?.Origin is not { Longitude: not null, Latitude: not null } origin)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "origin with longitude and latitude is required."));
        }

        return (body.Minutes, body.Meters) switch
        {
            ({ } minutes, null) => (ToRequest(body, origin, (minutes, ServiceAreaImpedance.TravelTime)), null),
            (null, { } meters) => (ToRequest(body, origin, (meters, ServiceAreaImpedance.Distance)), null),
            _ => (null, StandardErrorHelpers.CreateBadRequest(context, "Give either minutes or meters.")),
        };
    }

    private static TravelTimeAreaRequest ToRequest(
        TravelTimeAreasRequestBody body,
        TravelTimeAreaOrigin origin,
        (double[] Values, ServiceAreaImpedance Impedance) limits)
        => new(new RoutePoint(origin.Longitude!.Value, origin.Latitude!.Value), limits.Values, limits.Impedance)
        {
            TravelMode = body.TravelMode,
        };

    private static TravelTimeAreasResponse ToResponse(TravelTimeAreaRequest request, TravelTimeAreaResult result)
    {
        var byDistance = request.Impedance == ServiceAreaImpedance.Distance;
        return new TravelTimeAreasResponse
        {
            TravelMode = result.TravelMode,
            Areas = result.Areas
                .Select(area => new TravelTimeAreaResponseItem
                {
                    Minutes = byDistance ? null : area.Limit,
                    Meters = byDistance ? area.Limit : null,
                    Geometry = ParseGeometry(area.GeometryGeoJson),
                })
                .ToArray(),
        };
    }

    private static JsonElement? ParseGeometry(string? geoJson)
    {
        if (string.IsNullOrEmpty(geoJson))
        {
            return null;
        }

        using var document = JsonDocument.Parse(geoJson);
        return document.RootElement.Clone();
    }

    private static string LimitKind(ServiceAreaImpedance impedance)
        => impedance == ServiceAreaImpedance.Distance ? MetersLimitKind : MinutesLimitKind;
}
