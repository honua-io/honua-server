// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class AdminCustomMetadataFieldsEndpoints
{
    public static void MapAdminCustomMetadataFieldsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin")
            .WithApiVersionSet().HasApiVersion(1, 0)
            .WithTags("Admin", "Metadata").RequireAdminAuthorization();
        group.MapGet("/metadata/custom-fields", GetSchemasAsync)
            .WithName("GetAdminMetadataCustomFields");
        group.MapPut("/metadata/custom-fields", UpdateSchemasAsync)
            .WithName("UpdateAdminMetadataCustomFields");
    }

    private static async Task<IResult> GetSchemasAsync(
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider provider)
    {
        var snapshot = await provider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        return Respond(snapshot);
    }

    private static async Task<IResult> UpdateSchemasAsync(
        UpdateMetadataCustomFieldSchemasRequest request,
        HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(request.Etag))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, 400, "An ETag from the custom-fields read is required.");
        }

        var fields = request.Fields ?? [];
        var errors = MetadataV2CustomFieldValidator.ValidateSchemas(fields);
        if (errors.Count > 0)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, 400, string.Join(" ", errors));
        }

        var store = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var snapshot = await store.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        if (!string.Equals(snapshot.Etag, request.Etag, StringComparison.Ordinal))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, 409, "Metadata changed. Reload before saving.");
        }

        MetadataV2GraphSnapshot saved;
        try
        {
            var updated = snapshot.Graph with
            {
                CustomFieldSchemas = fields.ToArray(),
                Revision = snapshot.Graph.Revision + 1
            };
            saved = await store.SaveAsync(updated, snapshot.Etag, context.RequestAborted).ConfigureAwait(false);
        }
        catch (MetadataV2GraphConcurrencyException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, 409, "Metadata changed. Reload before saving.");
        }
        catch (InvalidDataException ex)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, 400, ex.Message);
        }

        var cache = context.RequestServices.GetRequiredService<OutputCacheInvalidationService>();
        await cache.InvalidateServiceCatalogAsync(null, null, context.RequestAborted).ConfigureAwait(false);
        return Respond(saved);
    }

    private static IResult Respond(MetadataV2GraphSnapshot snapshot) =>
        Results.Json(
            ApiResponse<MetadataCustomFieldSchemasResponse>.CreateSuccess(new MetadataCustomFieldSchemasResponse
            {
                Etag = snapshot.Etag,
                Fields = snapshot.Graph.CustomFieldSchemas
            }),
            DiscoveryMetadataJsonContext.Default.ApiResponseMetadataCustomFieldSchemasResponse);
}
