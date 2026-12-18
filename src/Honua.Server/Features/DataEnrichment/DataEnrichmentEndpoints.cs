// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Server.Features.DataEnrichment.Models;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Server.Features.DataEnrichment;

internal static class DataEnrichmentEndpoints
{
    private const string EnrichmentTag = "Data Enrichment";

    public static IEndpointRouteBuilder MapDataEnrichmentEndpoints(
        this IEndpointRouteBuilder endpoints,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.All;

        if (plane.IncludesPublic)
        {
            MapPublicEnrichmentEndpoints(endpoints);
        }

        if (plane.IncludesAdmin)
        {
            // Admin registration surface for the managed catalog. No-ops on
            // non-Postgres profiles where the registry store is unavailable.
            endpoints.MapEnrichmentDatasetAdminEndpoints();
        }

        return endpoints;
    }

    private static void MapPublicEnrichmentEndpoints(IEndpointRouteBuilder endpoints)
    {
        MapEnrichmentDiscoveryEndpoints(endpoints);
        MapEnrichExecutionEndpoint(endpoints);
    }

    private static void MapEnrichmentDiscoveryEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/enrich/catalog", DataEnrichmentRequestHandlers.HandleCatalogGet)
            .WithName("ListEnrichmentCatalog")
            .WithDisplayName("List Enrichment Catalog")
            .WithSummary("List registered enrichment datasets")
            .WithDescription("Returns the operator-curated catalog of enrichment datasets that callers may reference by key from POST /api/enrich.")
            .WithTags(EnrichmentTag)
            .Produces<EnrichmentCatalogResponse>(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status402PaymentRequired)
            .AllowAnonymous();

        endpoints.MapGet("/api/enrich/datasets", (Delegate)DataEnrichmentRequestHandlers.HandleDatasetsGet)
            .WithName("ListEnrichmentDatasets")
            .WithDisplayName("List Enrichment Datasets")
            .WithSummary("Discover managed enrichment datasets")
            .WithDescription("Returns the managed enrichment-dataset catalog visible to the caller's edition, with provenance, attribution, and license metadata.")
            .WithTags(EnrichmentTag)
            .Produces<EnrichmentDatasetsResponse>(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status402PaymentRequired)
            .AllowAnonymous();

        endpoints.MapGet("/api/enrich/datasets/{id}", (Delegate)DataEnrichmentRequestHandlers.HandleDatasetGet)
            .WithName("GetEnrichmentDataset")
            .WithDisplayName("Get Enrichment Dataset")
            .WithSummary("Discover a single managed enrichment dataset")
            .WithDescription("Returns a single managed enrichment dataset by id, filtered by the caller's edition.")
            .WithTags(EnrichmentTag)
            .Produces<EnrichmentDatasetMetadata>(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .AllowAnonymous();
    }

    private static void MapEnrichExecutionEndpoint(IEndpointRouteBuilder endpoints)
    {
        // Cast to Delegate so the route-handler MapPost overload is selected rather
        // than the RequestDelegate overload (the handler's single-HttpContext /
        // Task<IResult> shape otherwise matches RequestDelegate and trips ASP0016).
        endpoints.MapPost("/api/enrich", (Delegate)DataEnrichmentRequestHandlers.HandleEnrichPost)
            .WithName("EnrichFeatures")
            .WithDisplayName("Enrich Features")
            .WithSummary("Enrich a source layer with attributes from an enrichment dataset")
            .WithDescription(
                "Spatially joins a registered source layer to a registered enrichment dataset and "
                + "returns each source feature enriched with a match count and the dataset's carried "
                + "attributes. Operates over registered layers only.")
            .WithTags(EnrichmentTag)
            .Accepts<EnrichmentRequest>("application/json")
            .Produces(StatusCodes.Status200OK, contentType: "application/geo+json")
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status501NotImplemented)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .RequireAuthorization();
    }
}
