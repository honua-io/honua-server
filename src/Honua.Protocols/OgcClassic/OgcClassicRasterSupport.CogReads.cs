// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Rendering;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    private const int ReprojectedTileSize = 256;

    private static async Task<CogTileRead[]> CoverRegisteredCogsAsync(
        HttpContext context,
        (CogRegistration[] Registrations, CogMercatorExtent Extent, RasterMapRenderInput Input) map,
        CancellationToken cancellationToken)
    {
        var resolution = ComputeMercatorResolution(map.Extent, map.Input);
        var reads = new List<CogTileRead>();
        for (var order = 0; order < map.Registrations.Length; order++)
        {
            var registration = map.Registrations[order];
            var tiles = CogSupportMatrix.IsOnWebMercatorGrid(registration.Metadata!)
                ? CoverCogRegistration(registration, map.Extent, resolution)
                : await CoverReprojectedCogAsync(context, (registration.Metadata!, map.Extent, resolution), cancellationToken).ConfigureAwait(false);
            reads.AddRange(tiles.Select(tile => new CogTileRead(order, registration, tile)));
        }

        return [.. reads];
    }

    private static async Task<List<CogTileAddress>> CoverReprojectedCogAsync(
        HttpContext context,
        (CogMetadata Metadata, CogMercatorExtent Canvas, double Resolution) source,
        CancellationToken cancellationToken)
    {
        var footprint = await ResolveMercatorFootprintAsync(context, source.Metadata, cancellationToken).ConfigureAwait(false);
        var covered = footprint is { } known ? IntersectMercator(source.Canvas, known) : source.Canvas;
        if (covered is null)
        {
            return [];
        }

        var zoom = NeededCogZoom(source.Resolution, ReprojectedTileSize);
        var tiles = CoverMercatorExtent(covered, zoom, MaxCogMapTiles);
        while (tiles.Count > MaxCogMapTiles && zoom > 0)
        {
            tiles = CoverMercatorExtent(covered, --zoom, MaxCogMapTiles);
        }

        return tiles;
    }

    // Null when the footprint cannot be expressed in Web Mercator; every tile of the map is then asked for.
    private static async Task<RasterExtent?> ResolveMercatorFootprintAsync(
        HttpContext context,
        CogMetadata metadata,
        CancellationToken cancellationToken)
    {
        var extent = metadata.Extent;
        if (metadata.Srid == 3857)
        {
            return extent;
        }

        var transformed = await RasterMapRenderingPipeline.TryTransformExtentAsync(
            context,
            new SkiaMapRenderer.RenderExtent(extent.XMin, extent.YMin, extent.XMax, extent.YMax),
            metadata.Srid,
            3857,
            cancellationToken).ConfigureAwait(false);
        var bounds = transformed.Extent;
        return transformed.IsSuccess && double.IsFinite(bounds.MinX + bounds.MinY + bounds.MaxX + bounds.MaxY)
            ? new RasterExtent { XMin = bounds.MinX, YMin = bounds.MinY, XMax = bounds.MaxX, YMax = bounds.MaxY, Srid = 3857 }
            : null;
    }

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
            if (result is { Data.Length: > 0 } found)
            {
                target.Tiles[read] = found.Data;
            }
        }
        catch (CogTileRefusedException refused)
        {
            target.Refusal ??= refused.Lookup;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            target.RecordFailure(read, ex);
        }
    }
}
