// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.DataEnrichment.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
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
            .AddEndpointFilter(FilterDiscoveryAccessAsync)
            .Produces<EnrichmentCatalogResponse>(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status402PaymentRequired)
            .AllowAnonymous();

        endpoints.MapGet("/api/enrich/datasets", (Delegate)DataEnrichmentRequestHandlers.HandleDatasetsGet)
            .WithName("ListEnrichmentDatasets")
            .WithDisplayName("List Enrichment Datasets")
            .WithSummary("Discover managed enrichment datasets")
            .WithDescription("Returns the managed enrichment-dataset catalog visible to the caller's edition, with provenance, attribution, and license metadata.")
            .WithTags(EnrichmentTag)
            .AddEndpointFilter(FilterDiscoveryAccessAsync)
            .Produces<EnrichmentDatasetsResponse>(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status402PaymentRequired)
            .AllowAnonymous();

        endpoints.MapGet("/api/enrich/datasets/{id}", (Delegate)DataEnrichmentRequestHandlers.HandleDatasetGet)
            .WithName("GetEnrichmentDataset")
            .WithDisplayName("Get Enrichment Dataset")
            .WithSummary("Discover a single managed enrichment dataset")
            .WithDescription("Returns a single managed enrichment dataset by id, filtered by the caller's edition.")
            .WithTags(EnrichmentTag)
            .AddEndpointFilter(FilterDiscoveryAccessAsync)
            .Produces<EnrichmentDatasetMetadata>(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status404NotFound)
            .AllowAnonymous();
    }

    private static async ValueTask<object?> FilterDiscoveryAccessAsync(
        EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        if (await IsAnonymousCatalogClosedAsync(context).ConfigureAwait(false))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Public catalog is disabled.");
        }

        var result = await next(invocation).ConfigureAwait(false);
        if (result is not IValueHttpResult valueResult || (result is IStatusCodeHttpResult status && status.StatusCode is >= 400))
        {
            return result;
        }

        return valueResult.Value switch
        {
            EnrichmentCatalogResponse catalog => await FilterCatalogResponseAsync(context, catalog).ConfigureAwait(false),
            EnrichmentDatasetsResponse datasets => await FilterDatasetsResponseAsync(context, datasets).ConfigureAwait(false),
            EnrichmentDatasetMetadata dataset => await FilterSingleDatasetAsync(context, dataset).ConfigureAwait(false),
            _ => result,
        };
    }

    private static async Task<bool> IsAnonymousCatalogClosedAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            return false;
        }

        var store = context.RequestServices.GetService<IRuntimeServerSettingsStore>();
        if (store is null)
        {
            return false;
        }

        var settings = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        return settings is { PublicCatalogEnabled: false };
    }

    private static async Task<IResult> FilterCatalogResponseAsync(HttpContext context, EnrichmentCatalogResponse response)
    {
        var configCatalog = context.RequestServices.GetService<EnrichmentCatalog>();
        var visible = new List<EnrichmentDatasetDescriptor>(response.Datasets.Length);
        foreach (var descriptor in response.Datasets)
        {
            var layerId = configCatalog?.Resolve(descriptor.Key)?.LayerId;
            if (layerId is { } id && await CanReadLayerAsync(context, id).ConfigureAwait(false))
            {
                visible.Add(descriptor);
            }
        }

        return Results.Json(
            new EnrichmentCatalogResponse { Datasets = visible.ToArray() },
            EnrichmentJsonContext.Default.EnrichmentCatalogResponse);
    }

    private static async Task<IResult> FilterDatasetsResponseAsync(HttpContext context, EnrichmentDatasetsResponse response)
    {
        var visible = new List<EnrichmentDatasetMetadata>(response.Datasets.Length);
        foreach (var dataset in response.Datasets)
        {
            if (await CanReadLayerAsync(context, dataset.LayerId).ConfigureAwait(false))
            {
                visible.Add(dataset);
            }
        }

        return Results.Json(
            new EnrichmentDatasetsResponse { Datasets = visible.ToArray() },
            EnrichmentJsonContext.Default.EnrichmentDatasetsResponse);
    }

    private static async Task<IResult> FilterSingleDatasetAsync(HttpContext context, EnrichmentDatasetMetadata dataset)
        => await CanReadLayerAsync(context, dataset.LayerId).ConfigureAwait(false)
            ? Results.Json(dataset, EnrichmentJsonContext.Default.EnrichmentDatasetMetadata)
            : StandardErrorHelpers.CreateNotFound(
                context,
                "Unknown enrichment dataset",
                [$"No enrichment dataset is registered with id '{dataset.Id}' for your edition."]);

    private static async Task<bool> CanReadLayerAsync(HttpContext context, int layerId)
    {
        if (context.RequestServices.GetService<IMetadataV2GraphProvider>() is null)
        {
            return false;
        }

        var validation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId,
            scope: AccessScope.Read,
            requiredProtocol: null,
            cancellationToken: context.RequestAborted).ConfigureAwait(false);
        return validation.IsValid;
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
