// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    private const int ReprojectedTileSize = 256;

    // Every reprojected file shares one zoom, lowered until the whole map fits the read limit.
    private static async Task<CogTileRead[]> CoverRegisteredCogsAsync(
        HttpContext context,
        (CogRegistration[] Registrations, CogMercatorExtent Extent, RasterMapRenderInput Input) map,
        CancellationToken cancellationToken)
    {
        var resolution = ComputeMercatorResolution(map.Extent, map.Input);
        var stored = map.Registrations
            .SelectMany((registration, order) => CogSupportMatrix.IsOnWebMercatorGrid(registration.Metadata!)
                ? CoverCogRegistration(registration, map.Extent, resolution).Select(tile => new CogTileRead(order, registration, tile))
                : [])
            .ToArray();
        var areas = await ResolveReprojectedAreasAsync(context, (map.Registrations, map.Extent), cancellationToken).ConfigureAwait(false);
        var zoom = NeededCogZoom(resolution, ReprojectedTileSize);
        var reads = CoverAreas(areas, zoom);
        while (stored.Length + reads.Length > MaxCogMapTiles && zoom > 0 && areas.Count > 0)
        {
            reads = CoverAreas(areas, --zoom);
        }

        // The first registration holding a pixel wins, as in the tile routes, so store order is kept.
        return [.. stored.Concat(reads).OrderBy(static read => read.Order)];
    }

    private static CogTileRead[] CoverAreas(List<CogMapArea> areas, int zoom)
        => areas
            .SelectMany(area => CoverMercatorExtent(area.Covered, zoom, MaxCogMapTiles).Select(tile => new CogTileRead(area.Order, area.Registration, tile)))
            .Take(MaxCogMapTiles + 1)
            .ToArray();

    // Files outside the map are dropped with one transform per projection, before their own footprints are resolved.
    private static async Task<List<CogMapArea>> ResolveReprojectedAreasAsync(
        HttpContext context,
        (CogRegistration[] Registrations, CogMercatorExtent Canvas) map,
        CancellationToken cancellationToken)
    {
        var areas = new List<CogMapArea>();
        var canvasBySrid = new Dictionary<int, RasterExtent?>();
        var canvas = new RasterExtent { XMin = map.Canvas.XMin, YMin = map.Canvas.YMin, XMax = map.Canvas.XMax, YMax = map.Canvas.YMax, Srid = 3857 };
        for (var order = 0; order < map.Registrations.Length && areas.Count <= MaxCogMapTiles; order++)
        {
            var registration = map.Registrations[order];
            var metadata = registration.Metadata!;
            if (CogSupportMatrix.IsOnWebMercatorGrid(metadata))
            {
                continue;
            }

            if (!canvasBySrid.TryGetValue(metadata.Srid, out var nativeCanvas))
            {
                nativeCanvas = await TryTransformAsync(context, (canvas, metadata.Srid), cancellationToken).ConfigureAwait(false);
                canvasBySrid[metadata.Srid] = nativeCanvas;
            }

            if (nativeCanvas is { } native && !Overlaps(native, metadata.Extent))
            {
                continue;
            }

            var footprint = await TryTransformAsync(context, (metadata.Extent with { Srid = metadata.Srid }, 3857), cancellationToken).ConfigureAwait(false);
            if ((footprint is { } known ? IntersectMercator(map.Canvas, known) : map.Canvas) is { } covered)
            {
                areas.Add(new CogMapArea(order, registration, covered));
            }
        }

        return areas;
    }

    private static bool Overlaps(RasterExtent first, RasterExtent second)
        => first.XMin < second.XMax && second.XMin < first.XMax && first.YMin < second.YMax && second.YMin < first.YMax;

    // Null when the extent has no known image in the target projection; the caller then assumes an overlap.
    private static async Task<RasterExtent?> TryTransformAsync(
        HttpContext context,
        (RasterExtent Extent, int To) request,
        CancellationToken cancellationToken)
    {
        if (request.Extent.Srid == request.To)
        {
            return request.Extent;
        }

        return context.RequestServices.GetService<ICogFootprintTransformer>() is { } transformer
            ? await transformer.TransformFootprintAsync(request.Extent, request.To, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private sealed record CogMapArea(int Order, CogRegistration Registration, CogMercatorExtent Covered);

    private static async Task ReadRegisteredCogTilesAsync(
        CogTileReadTarget target,
        CogTileRead[] reads,
        CancellationToken cancellationToken)
    {
        var firsts = reads.GroupBy(static read => read.Order).Select(static group => group.First()).ToArray();
        foreach (var first in firsts)
        {
            await ReadSingleRegisteredTileAsync(target, first, cancellationToken).ConfigureAwait(false);
        }

        await Parallel.ForEachAsync(
            reads.Except(firsts),
            new ParallelOptions { MaxDegreeOfParallelism = MaxCogParallelReads, CancellationToken = cancellationToken },
            (read, token) => new ValueTask(ReadSingleRegisteredTileAsync(target, read, token)))
            .ConfigureAwait(false);
    }

    private static async Task ReadSingleRegisteredTileAsync(
        CogTileReadTarget target,
        CogTileRead read,
        CancellationToken cancellationToken)
    {
        var format = read.StoredLayout switch
        {
            { Compression: "JPEG" } => RasterFormat.JPEG,
            { } layout when CanDecodeRawCogSamples(layout) => RasterFormat.Raw,
            _ => RasterFormat.PNG,
        };
        try
        {
            var result = await target.Resolver.GetTileAsync(
                read.Registration!, read.Tile.Z, read.Tile.Y, read.Tile.X, format, cancellationToken)
                .ConfigureAwait(false);
            if (result is null && format == RasterFormat.Raw)
            {
                // Tiles along the edge and off-grid overviews are not stored as such; they are drawn as reprojected images.
                result = await target.Resolver.GetTileAsync(
                    read.Registration!, read.Tile.Z, read.Tile.Y, read.Tile.X, RasterFormat.PNG, cancellationToken)
                    .ConfigureAwait(false);
                format = RasterFormat.PNG;
            }

            if (result is { Data.Length: > 0 } found)
            {
                target.Tiles[read] = new CogTilePixels(found.Data, format == RasterFormat.Raw ? read.StoredLayout : null);
            }
        }
        catch (CogTileRefusedException refused) when (refused.Lookup.IsRefused)
        {
            target.RecordRefusal(read, refused);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            target.RecordFailure(read, ex);
        }
    }
}
