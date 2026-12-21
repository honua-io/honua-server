// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Infrastructure.Services;

namespace Honua.Infrastructure.Extensions;

public static class TemporaryFileEndpointExtensions
{
    public static IEndpointRouteBuilder MapTemporaryFileEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/temp")
            .WithTags("Temporary Files")
            .WithDisplayName("Temporary File Service");

        // Serve temporary files by ID
        group.MapGet("/{fileId}", GetTemporaryFile)
            .WithName("GetTemporaryFile")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Get temporary file by ID")
            .WithDescription("Retrieves a temporary file by its identifier. Files expire after their configured lifetime.")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> GetTemporaryFile(
        string fileId,
        HttpContext context,
        ITemporaryFileService temporaryFileService,
        CancellationToken cancellationToken = default)
    {
        var result = await temporaryFileService.GetTemporaryFileAsync(
            fileId,
            principal: context.User,
            cancellationToken: cancellationToken);

        if (result == null)
        {
            return Results.NotFound();
        }

        var (data, contentType) = result.Value;
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.File(data, contentType);
    }
}
