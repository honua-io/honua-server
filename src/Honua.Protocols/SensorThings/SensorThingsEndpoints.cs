// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.SensorThings.Models;
using Honua.Protocols.SensorThings.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Protocols.SensorThings;

// A SensorThings system query option the plan cannot honour fails the request instead of being ignored.
//
// Intentional divergence from IFeatureQueryService / IFeatureEditPipeline:
// OGC SensorThings API v1.0/v1.1 models an eight-entity relational sensing graph backed by
// dedicated sta_* tables and partitioned observation storage via ISensorThingsEntityStore
// (supporting deep inserts, HistoricalLocation side effects, Table 23 cascade deletes, and
// navigation-path OData filters) rather than generic feature layers. Shared OData filter parsing
// and SQL translation primitives are reused directly without duplicating filter semantics.
internal static partial class SensorThingsEndpoints
{
    internal const string BasePath = "/sta/v1.1";

    internal sealed class SensorThingsEndpointsLog
    {
    }

    public static IEndpointRouteBuilder MapSensorThingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ConfigureReadAuthorization(
            endpoints.MapGet("/sta/v1.1", HandleServiceRoot)
                .AddEndpointFilter(EnforceReadAccessAsync)
                .WithDisplayName("STA Service Document")
                .WithName("StaServiceDocument")
                .WithSummary("Discover the available SensorThings entity sets")
                .WithTags("SensorThings")
                .Produces<StaServiceDocument>(200, "application/json")
                .Produces(401)
                .Produces(403),
            endpoints);

        // Each route is a literal first argument to MapGet so the source-scan
        // governance can anchor every EndpointRegistry entry to a concrete
        // MapGet call; the typed {id:long} constraint normalises to {id}.
        ConfigureReadAuthorization(ConfigureCollection(endpoints.MapGet("/sta/v1.1/Things", HandleCoreRead), "Things"), endpoints);
        ConfigureReadAuthorization(ConfigureById(endpoints.MapGet("/sta/v1.1/Things({id:long})", HandleCoreRead), "Things"), endpoints);
        ConfigureReadAuthorization(ConfigureCollection(endpoints.MapGet("/sta/v1.1/Sensors", HandleCoreRead), "Sensors"), endpoints);
        ConfigureReadAuthorization(ConfigureById(endpoints.MapGet("/sta/v1.1/Sensors({id:long})", HandleCoreRead), "Sensors"), endpoints);
        ConfigureReadAuthorization(ConfigureCollection(endpoints.MapGet("/sta/v1.1/ObservedProperties", HandleCoreRead), "ObservedProperties"), endpoints);
        ConfigureReadAuthorization(ConfigureById(endpoints.MapGet("/sta/v1.1/ObservedProperties({id:long})", HandleCoreRead), "ObservedProperties"), endpoints);
        ConfigureReadAuthorization(ConfigureCollection(endpoints.MapGet("/sta/v1.1/Datastreams", HandleCoreRead), "Datastreams"), endpoints);
        ConfigureReadAuthorization(ConfigureById(endpoints.MapGet("/sta/v1.1/Datastreams({id:long})", HandleCoreRead), "Datastreams"), endpoints);
        ConfigureReadAuthorization(ConfigureCollection(endpoints.MapGet("/sta/v1.1/Observations", HandleCoreRead), "Observations"), endpoints);
        ConfigureReadAuthorization(ConfigureById(endpoints.MapGet("/sta/v1.1/Observations({id:long})", HandleCoreRead), "Observations"), endpoints);

        ConfigureReadAuthorization(
            endpoints.MapGet("/sta/v1.1/Datastreams({id:long})/Observations", HandleCoreRead)
                .AddEndpointFilter(EnforceReadAccessAsync)
                .WithDisplayName("STA Datastream Observations")
                .WithName("StaDatastreamObservations")
                .WithSummary("Get the Observations of a Datastream")
                .WithTags("SensorThings")
                .Produces<StaEntitySet<StaObservation>>(200, "application/json")
                .Produces(400)
                .Produces(401)
                .Produces(403)
                .Produces(404)
                .Produces(501),
            endpoints);

        ConfigureReadAuthorization(ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Things({id:long})/Datastreams", HandleCoreRead), "ThingsDatastreams"), endpoints);
        ConfigureReadAuthorization(ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Sensors({id:long})/Datastreams", HandleCoreRead), "SensorsDatastreams"), endpoints);
        ConfigureReadAuthorization(ConfigureNavigation(endpoints.MapGet("/sta/v1.1/ObservedProperties({id:long})/Datastreams", HandleCoreRead), "ObservedPropertiesDatastreams"), endpoints);
        ConfigureReadAuthorization(ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Datastreams({id:long})/Thing", HandleCoreRead), "DatastreamsThing"), endpoints);
        ConfigureReadAuthorization(ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Datastreams({id:long})/Sensor", HandleCoreRead), "DatastreamsSensor"), endpoints);
        ConfigureReadAuthorization(ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Datastreams({id:long})/ObservedProperty", HandleCoreRead), "DatastreamsObservedProperty"), endpoints);
        ConfigureReadAuthorization(ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Observations({id:long})/Datastream", HandleCoreRead), "ObservationsDatastream"), endpoints);

        // Phase 2 ingest (REST/bulk observation creation + datastream creation) and
        // Phase 3 real-time streaming (SSE/WebSocket) are mapped from their partial-class
        // files so each route stays a literal MapPost/MapGet the source-scan governance can
        // anchor to an EndpointRegistry entry.
        MapCoreEntityEndpoints(endpoints);
        Streaming.ObservationStreamEndpoints.MapSensorThingsStreamEndpoints(endpoints);

        return endpoints;
    }

    private static RouteHandlerBuilder ConfigureCollection(RouteHandlerBuilder builder, string entitySet) =>
        builder
            .AddEndpointFilter(EnforceReadAccessAsync)
            .WithDisplayName($"STA {entitySet}")
            .WithName($"Sta{entitySet}")
            .WithSummary($"List {entitySet}")
            .WithTags("SensorThings")
            .Produces(200, contentType: "application/json")
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(501);

    private static RouteHandlerBuilder ConfigureById(RouteHandlerBuilder builder, string entitySet) =>
        builder
            .AddEndpointFilter(EnforceReadAccessAsync)
            .WithDisplayName($"STA {entitySet} by id")
            .WithName($"Sta{entitySet}ById")
            .WithSummary($"Get a single {entitySet} entity by id")
            .WithTags("SensorThings")
            .Produces(200, contentType: "application/json")
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(501);

    private static string StaBase(HttpContext context) => $"{BaseUrlResolver.GetBaseUrl(context)}{BasePath}";

    private static async Task<IResult> HandleServiceRoot(
        HttpContext context,
        [FromServices] ISensorThingsEntityStore store)
    {
        if (RequireReadAccess(context) is { } denied)
        {
            return denied;
        }

        var staBase = StaBase(context);
        var unresolved = await store.CountUnresolvedFeaturesAsync(context.RequestAborted).ConfigureAwait(false);
        if (context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("SensorThings:ConformantProfile") && unresolved > 0)
            return StandardErrorHelpers.CreateServiceUnavailable(context, "The conformant sensing profile requires explicit reconciliation of legacy FeatureOfInterest associations.");
        var document = new StaServiceDocument
        {
            Value =
            [
                new() { Name = "Things", Url = $"{staBase}/Things" },
                new() { Name = "Sensors", Url = $"{staBase}/Sensors" },
                new() { Name = "ObservedProperties", Url = $"{staBase}/ObservedProperties" },
                new() { Name = "Datastreams", Url = $"{staBase}/Datastreams" },
                new() { Name = "Observations", Url = $"{staBase}/Observations" },
                new() { Name = "Locations", Url = $"{staBase}/Locations" },
                new() { Name = "HistoricalLocations", Url = $"{staBase}/HistoricalLocations" },
                new() { Name = "FeaturesOfInterest", Url = $"{staBase}/FeaturesOfInterest" }
            ],
            ServerSettings = new StaServerSettings { UnresolvedFeatureOfInterestCount = unresolved }
        };
        return Results.Json(document, SensorThingsJsonContext.Default.StaServiceDocument);
    }

}
