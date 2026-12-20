// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class CatalogSearchEndpoints
{
    public static void MapCatalogSearchEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/catalog")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Services")
            .RequireAdminAuthorization();

        group.MapGet("/search", HandleSearchAsync)
            .WithName("searchCatalog")
            .WithDisplayName("Search Catalog")
            .Produces<ApiResponse<CatalogSearchResponse>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    internal static async Task<IResult> HandleSearchAsync(
        [FromServices] IMetadataV2GraphProvider graphProvider,
        HttpContext context)
    {
        var parsed = CatalogSearchQueryParser.Parse(context.Request.Query);
        if (!parsed.IsSuccess)
        {
            return Results.Json(
                ApiResponse<object>.Failure(parsed.Error!),
                CatalogSearchJsonContext.Default.ApiResponseObject,
                statusCode: StatusCodes.Status400BadRequest);
        }

        var parsedQuery = parsed.Query!;

        var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
        var denial = await gate.EvaluateAuthorizationAsync(
            context, OperatorResourceType.Catalog, OperatorOperation.Read).ConfigureAwait(false);
        if (denial is not null)
        {
            return denial;
        }

        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        if (ServiceCatalogPage.FolderIsMissing(snapshot, parsedQuery.FolderId, tenantId))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "Folder not found.");
        }

        context.Response.Headers.ETag = snapshot.Etag;
        context.Response.Headers.CacheControl = "no-store";
        var result = CatalogSearchService.Execute(snapshot, parsedQuery, new CatalogSearchScope { TenantId = tenantId });
        return Results.Json(
            ApiResponse<CatalogSearchResponse>.CreateSuccess(result),
            CatalogSearchJsonContext.Default.ApiResponseCatalogSearchResponse,
            statusCode: StatusCodes.Status200OK);
    }
}
