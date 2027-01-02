// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Rendering;

// Turns a refused COG tile into the calling protocol's own error envelope.
internal static class CogTileRefusalHttpResults
{
    internal static IResult? TryCreate(HttpContext context, CogTileLookup lookup)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (lookup.AdmissionDenial is { } denial)
        {
            return RasterAdmissionHttpResults.ToHttpResult(context, denial);
        }

        if (lookup.Failure is { } failure)
        {
            return Create(context, failure);
        }

        return lookup.Result is null && lookup.ReadFailed ? CreateUnavailable(context) : null;
    }

    internal static IResult CreateUnavailable(HttpContext context)
        => StandardErrorResponseFormatter.FormatError(
            context,
            new StandardErrorResponse(
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "The layer's COG imagery could not be read."),
            new ErrorResponseFormatterOptions { GeoServicesUseHttpStatus = true });

    // Tile clients act on the transport status, so GeoServices routes carry it as well.
    private static IResult Create(HttpContext context, CogTileFailure failure)
        => StandardErrorResponseFormatter.FormatError(
            context,
            failure.IsUnsupportedMedia
                ? new StandardErrorResponse(StatusCodes.Status415UnsupportedMediaType, "Unsupported Media Type", failure.Message)
                : StandardErrorResponse.BadRequest(failure.Message),
            new ErrorResponseFormatterOptions { GeoServicesUseHttpStatus = true, MachineCode = failure.Code });
}
