// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Features.Admin;
using Honua.Server.Features.Console.Models;
using Honua.Server.Features.Console.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Console;

internal static class CatalogDiscoveryEndpoints
{
    internal sealed class CatalogDiscoveryEndpointsLog;

    public static void MapCatalogDiscoveryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/console/catalog-endpoints")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Console")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/{environmentId}", HandleGetRegistry)
            .WithDisplayName("Get Catalog Discovery Registry")
            .WithSummary("Returns the environment's catalog discovery-endpoints registry: the set of discovery dialects the server publishes, each endpoint's on/off and auto-default-vs-opt-in state, feeders, and aggregate counts.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/{environmentId}/{endpointKey}", HandleGetEndpoint)
            .WithDisplayName("Get Catalog Discovery Endpoint Detail")
            .WithSummary("Returns one discovery endpoint with its header facts and mirrored items table.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/{environmentId}/{endpointKey}/items/{itemId}", HandleGetItem)
            .WithDisplayName("Get Catalog Discovery Item")
            .WithSummary("Returns one catalog item with its identity, catalog-presentation, service-binding, and standards-mapping field groups.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));
    }

    private static async Task<Results<Ok<ApiResponse<CatalogDiscoveryRegistry>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleGetRegistry(
        string environmentId,
        [FromServices] ICatalogDiscoveryRegistryStore store,
        [FromServices] ILogger<CatalogDiscoveryEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            var registry = await store.GetRegistryAsync(environmentId, context.RequestAborted).ConfigureAwait(false);
            if (registry is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Catalog discovery registry not found for environment."));
            }

            return TypedResults.Ok(ApiResponse<CatalogDiscoveryRegistry>.CreateSuccess(registry));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all: this is the request-handling boundary for the catalog
        // discovery registry endpoint; the failure is logged and mapped to a generic error response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "catalog-endpoints.registry", ex);
            return TypedResults.Problem(
                title: "Catalog discovery registry lookup failed",
                detail: "An internal error occurred while reading the catalog discovery registry.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<CatalogEndpointDetail>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleGetEndpoint(
        string environmentId,
        string endpointKey,
        [FromServices] ICatalogDiscoveryRegistryStore store,
        [FromServices] ILogger<CatalogDiscoveryEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            var detail = await store.GetEndpointAsync(environmentId, endpointKey, context.RequestAborted).ConfigureAwait(false);
            if (detail is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Catalog discovery endpoint not found."));
            }

            return TypedResults.Ok(ApiResponse<CatalogEndpointDetail>.CreateSuccess(detail));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all: this is the request-handling boundary for the catalog
        // discovery endpoint-detail endpoint; the failure is logged and mapped to a generic error response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "catalog-endpoints.detail", ex);
            return TypedResults.Problem(
                title: "Catalog discovery endpoint lookup failed",
                detail: "An internal error occurred while reading the catalog discovery endpoint.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<CatalogItem>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleGetItem(
        string environmentId,
        string endpointKey,
        string itemId,
        [FromServices] ICatalogDiscoveryRegistryStore store,
        [FromServices] ILogger<CatalogDiscoveryEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            var item = await store.GetItemAsync(environmentId, endpointKey, itemId, context.RequestAborted).ConfigureAwait(false);
            if (item is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Catalog discovery item not found."));
            }

            return TypedResults.Ok(ApiResponse<CatalogItem>.CreateSuccess(item));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all: this is the request-handling boundary for the catalog
        // discovery item endpoint; the failure is logged and mapped to a generic error response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "catalog-endpoints.item", ex);
            return TypedResults.Problem(
                title: "Catalog discovery item lookup failed",
                detail: "An internal error occurred while reading the catalog discovery item.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
