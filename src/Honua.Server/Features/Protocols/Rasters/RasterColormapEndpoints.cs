// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Serialization;
using Honua.Core.Features.Raster.Rendering;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Protocols.Rasters;

// The colormap ids and colours that raster tile routes accept in colormapName. They are the same for every caller.
internal static class RasterColormapEndpoints
{
    private const int ChannelCount = 4;

    public static void MapRasterColormapEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/raster")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Rasters")
            .AllowAnonymous();

        group.MapGet("/colormaps", ListColormaps)
            .WithDisplayName("List Raster Colormaps")
            .WithSummary("List the colormap ids raster tile routes accept in colormapName")
            .Produces<RasterColormapList>();

        group.MapGet("/colormaps/{colormapId}", GetColormap)
            .WithDisplayName("Get Raster Colormap")
            .WithSummary("Get the 256 RGBA colours of a colormap, keyed by display value")
            .Produces<Dictionary<string, int[]>>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static IResult ListColormaps()
        => Results.Json(new RasterColormapList(RasterColormapCatalog.Ids), RasterColormapJsonContext.Default.RasterColormapList);

    private static IResult GetColormap(HttpContext context, string colormapId)
    {
        if (RasterColormapCatalog.Find(colormapId) is not { } table)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Colormap not found. GET /api/v1/raster/colormaps lists the available ids.");
        }

        var colors = Enumerable.Range(0, RasterColormapCatalog.EntryCount).ToDictionary(
            static value => value.ToString(CultureInfo.InvariantCulture),
            value => Array.ConvertAll(table.Slice(value * ChannelCount, ChannelCount).ToArray(), static channel => (int)channel));
        return Results.Json(colors, RasterColormapJsonContext.Default.DictionaryStringInt32Array);
    }
}

internal sealed record RasterColormapList(IReadOnlyList<string> Colormaps);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RasterColormapList))]
[JsonSerializable(typeof(Dictionary<string, int[]>))]
internal sealed partial class RasterColormapJsonContext : JsonSerializerContext;
