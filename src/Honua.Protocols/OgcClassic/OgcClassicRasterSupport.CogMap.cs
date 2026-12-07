// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    private const int MaxCogMapTiles = 64;
    private const int MaxFallbackCogTiles = 16;
    private const int MaxCogParallelReads = 8;
    private const double CogWorldSpan = 2 * Math.PI * 6378137d;
    private const double CogEdgeTolerance = 1e-6;
    private const double MaxMercatorLatitude = 85.0511287798066;
    private const string CogEntitlementKey = "raster.cloud-cog-serving";

    private readonly record struct CogTileAddress(int Z, int X, int Y);

    private readonly record struct CogTileRead(int Order, CogRegistration? Registration, CogTileAddress Tile);

    private readonly record struct CogMercatorExtent(double XMin, double YMin, double XMax, double YMax);

    private readonly record struct CogMapComposeInput(
        CogMercatorExtent MercatorExtent,
        RasterMapRenderInput RenderInput,
        IReadOnlyList<CogTileRead> Reads,
        ConcurrentDictionary<CogTileRead, byte[]> Tiles);

    private static async Task<RasterMapRenderResult> TryRenderCogMapLayerAsync(
        HttpContext context,
        RasterMapRenderInput input,
        CancellationToken cancellationToken)
    {
        var cogResolver = context.RequestServices.GetService<ICogTileResolver>();
        if (cogResolver is null || input.Snapshot is null || string.IsNullOrWhiteSpace(input.PublicationId))
        {
            return default;
        }

        var lookupLayerId = ResolveBoundCogLayerId(input.Snapshot, input.PublicationId);
        if (lookupLayerId is null)
        {
            return default;
        }

        var rasterStore = context.RequestServices.GetService<IRasterStore>();
        if (rasterStore is not null &&
            await rasterStore.GetPrimaryRasterInfoAsync(lookupLayerId.Value, cancellationToken).ConfigureAwait(false) is not null)
        {
            return default;
        }

        var mercatorExtent = await ResolveMercatorExtentAsync(context, input, cancellationToken).ConfigureAwait(false);
        if (mercatorExtent is null)
        {
            return default;
        }

        var registrations = await ListScannedMercatorCogsAsync(context, lookupLayerId.Value, cancellationToken)
            .ConfigureAwait(false);
        if (registrations.Length > 0)
        {
            return await RenderFromRegisteredCogsAsync(
                context,
                (cogResolver, registrations, mercatorExtent.Value, input),
                cancellationToken).ConfigureAwait(false);
        }

        return await RenderFromFallbackCogResolverAsync(
            context,
            (cogResolver, lookupLayerId.Value, mercatorExtent.Value, input),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ResolvedExtent?> TryResolveCogExtentAsync(
        HttpContext context,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var cogStore = context.RequestServices.GetService<ICogStore>();
        if (cogStore is null)
        {
            return null;
        }

        var registrations = await cogStore.ListByLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        var scanned = registrations
            .Where(static reg => reg.Metadata is { Width: > 0, Height: > 0 })
            .ToArray();
        if (scanned.Length == 0)
        {
            return null;
        }

        var srid = scanned[0].Metadata!.Extent.Srid is > 0 ? scanned[0].Metadata!.Extent.Srid!.Value : scanned[0].Metadata!.Srid;
        var matching = scanned.Where(reg => (reg.Metadata!.Extent.Srid ?? reg.Metadata!.Srid) == srid).ToArray();
        return new ResolvedExtent
        {
            West = matching.Min(static reg => reg.Metadata!.Extent.XMin),
            South = matching.Min(static reg => reg.Metadata!.Extent.YMin),
            East = matching.Max(static reg => reg.Metadata!.Extent.XMax),
            North = matching.Max(static reg => reg.Metadata!.Extent.YMax),
            Srid = srid > 0 ? srid : 3857
        };
    }

    private static int? ResolveBoundCogLayerId(MetadataV2GraphSnapshot snapshot, string publicationId)
    {
        if (!snapshot.Index.PublicationsById.TryGetValue(publicationId, out var publication))
        {
            return null;
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(publication);
        if (storageLayerId is not { } lookupLayerId ||
            CogPublicationBinding.Resolve(snapshot, lookupLayerId)?.Metadata.Id != publicationId)
        {
            return null;
        }

        return lookupLayerId;
    }

    private static async Task<CogRegistration[]> ListScannedMercatorCogsAsync(
        HttpContext context,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var cogStore = context.RequestServices.GetService<ICogStore>();
        if (cogStore is null)
        {
            return [];
        }

        var registrations = await cogStore.ListByLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        return registrations
            .Where(static reg => reg.Metadata is { Width: > 0, Height: > 0, Srid: 3857 })
            .ToArray();
    }

    private static async Task<RasterMapRenderResult> RenderFromRegisteredCogsAsync(
        HttpContext context,
        (ICogTileResolver Resolver, CogRegistration[] Registrations, CogMercatorExtent Extent, RasterMapRenderInput Input) plan,
        CancellationToken cancellationToken)
    {
        if (!IsCogServingEntitled(context))
        {
            return new RasterMapRenderResult(null, CreateCogEntitlementError(context));
        }

        var resolution = Math.Max(
            (plan.Extent.XMax - plan.Extent.XMin) / plan.Input.Width,
            (plan.Extent.YMax - plan.Extent.YMin) / plan.Input.Height);
        var reads = plan.Registrations
            .SelectMany((registration, order) => CoverCogRegistration(registration, plan.Extent, resolution)
                .Select(tile => new CogTileRead(order, registration, tile)))
            .ToArray();
        if (reads.Length == 0 || reads.Length > MaxCogMapTiles)
        {
            return default;
        }

        var tiles = await ReadRegisteredCogTilesAsync(plan.Resolver, reads, cancellationToken).ConfigureAwait(false);
        if (tiles.IsEmpty)
        {
            return default;
        }

        var bytes = ComposeCogMapPng(new CogMapComposeInput(plan.Extent, plan.Input, reads, tiles));
        return new RasterMapRenderResult(bytes, null);
    }

    private static async Task<RasterMapRenderResult> RenderFromFallbackCogResolverAsync(
        HttpContext context,
        (ICogTileResolver Resolver, int LayerId, CogMercatorExtent Extent, RasterMapRenderInput Input) plan,
        CancellationToken cancellationToken)
    {
        var resolution = Math.Max(
            (plan.Extent.XMax - plan.Extent.XMin) / plan.Input.Width,
            (plan.Extent.YMax - plan.Extent.YMin) / plan.Input.Height);
        var zoom = ChooseFallbackCogZoom(plan.Extent, resolution);
        var tilesToRead = CoverMercatorExtent(plan.Extent, zoom, MaxFallbackCogTiles);
        if (tilesToRead.Count == 0 || tilesToRead.Count > MaxFallbackCogTiles)
        {
            return default;
        }

        var reads = tilesToRead.Select(static tile => new CogTileRead(0, null, tile)).ToArray();
        var tiles = new ConcurrentDictionary<CogTileRead, byte[]>();
        foreach (var read in reads)
        {
            var lookup = await plan.Resolver.GetTileForLayerAsync(
                plan.LayerId, read.Tile.Z, read.Tile.Y, read.Tile.X, RasterFormat.PNG, cancellationToken)
                .ConfigureAwait(false);
            if (lookup.EditionGateHit)
            {
                return new RasterMapRenderResult(null, CreateCogEntitlementError(context));
            }

            if (lookup.Result is { Data.Length: > 0 } found)
            {
                tiles[read] = found.Data;
            }
        }

        if (tiles.IsEmpty)
        {
            return default;
        }

        var bytes = ComposeCogMapPng(new CogMapComposeInput(plan.Extent, plan.Input, reads, tiles));
        return new RasterMapRenderResult(bytes, null);
    }

    private static async Task<CogMercatorExtent?> ResolveMercatorExtentAsync(
        HttpContext context,
        RasterMapRenderInput input,
        CancellationToken cancellationToken)
    {
        var extent = input.Extent;
        if (SpatialReferenceExtensions.IsWebMercatorSrid(input.RequestSrid))
        {
            return new CogMercatorExtent(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY);
        }

        if (GeographicSridClassifier.IsGeographicSrid(input.RequestSrid))
        {
            var minLon = Math.Clamp(extent.MinX, -180d, 180d);
            var maxLon = Math.Clamp(extent.MaxX, -180d, 180d);
            var minLat = Math.Clamp(extent.MinY, -MaxMercatorLatitude, MaxMercatorLatitude);
            var maxLat = Math.Clamp(extent.MaxY, -MaxMercatorLatitude, MaxMercatorLatitude);
            if (maxLon <= minLon || maxLat <= minLat)
            {
                return null;
            }

            var (minX, minY) = WebMercatorMath.LonLatToWebMercator(minLon, minLat);
            var (maxX, maxY) = WebMercatorMath.LonLatToWebMercator(maxLon, maxLat);
            return new CogMercatorExtent(minX, minY, maxX, maxY);
        }

        var transformed = await RasterMapRenderingPipeline.TryTransformExtentAsync(
            context, extent, input.RequestSrid, 3857, cancellationToken).ConfigureAwait(false);
        return transformed.IsSuccess
            ? new CogMercatorExtent(transformed.Extent.MinX, transformed.Extent.MinY, transformed.Extent.MaxX, transformed.Extent.MaxY)
            : null;
    }

    private readonly record struct CogTileReadTarget(
        ICogTileResolver Resolver,
        ConcurrentDictionary<CogTileRead, byte[]> Tiles);

    private static async Task<ConcurrentDictionary<CogTileRead, byte[]>> ReadRegisteredCogTilesAsync(
        ICogTileResolver resolver,
        CogTileRead[] reads,
        CancellationToken cancellationToken)
    {
        var tiles = new ConcurrentDictionary<CogTileRead, byte[]>();
        var target = new CogTileReadTarget(resolver, tiles);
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
        return tiles;
    }

    private static async Task ReadSingleRegisteredTileAsync(
        CogTileReadTarget target,
        CogTileRead read,
        CancellationToken cancellationToken)
    {
        var registration = read.Registration!;
        var metadata = registration.Metadata!;
        var format = metadata.Compression == "JPEG"
            ? RasterFormat.JPEG
            : CanDecodeRawCogSamples(metadata) ? RasterFormat.Raw : RasterFormat.PNG;
        try
        {
            var result = await target.Resolver.GetTileAsync(
                registration, read.Tile.Z, read.Tile.Y, read.Tile.X, format, cancellationToken)
                .ConfigureAwait(false);
            if (result is { Data.Length: > 0 })
            {
                target.Tiles[read] = result.Data;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            _ = ex;
        }
    }

    private static byte[]? ComposeCogMapPng(CogMapComposeInput compose)
    {
        var width = compose.RenderInput.Width;
        var height = compose.RenderInput.Height;
        var imageInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var mercatorSurface = SKSurface.Create(imageInfo);
        if (mercatorSurface is null)
        {
            return null;
        }

        mercatorSurface.Canvas.Clear(SKColors.Transparent);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        var scaleX = width / (compose.MercatorExtent.XMax - compose.MercatorExtent.XMin);
        var scaleY = height / (compose.MercatorExtent.YMax - compose.MercatorExtent.YMin);

        foreach (var read in compose.Reads.Reverse())
        {
            if (!compose.Tiles.TryGetValue(read, out var data))
            {
                continue;
            }

            using var image = DecodeCogTileImage(data, read.Registration?.Metadata);
            if (image is null)
            {
                continue;
            }

            var bounds = TileMath.GetTileBounds(read.Tile.X, read.Tile.Y, read.Tile.Z);
            var destination = new SKRect(
                (float)((bounds.XMin - compose.MercatorExtent.XMin) * scaleX),
                (float)((compose.MercatorExtent.YMax - bounds.YMax) * scaleY),
                (float)((bounds.XMax - compose.MercatorExtent.XMin) * scaleX),
                (float)((compose.MercatorExtent.YMax - bounds.YMin) * scaleY));
            mercatorSurface.Canvas.DrawImage(image, destination, sampling);
        }

        using var mercatorSnapshot = mercatorSurface.Snapshot();
        if (!GeographicSridClassifier.IsGeographicSrid(compose.RenderInput.RequestSrid))
        {
            using var encoded = mercatorSnapshot.Encode(SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }

        return ResampleMercatorToGeographicPng(mercatorSnapshot, compose.MercatorExtent, compose.RenderInput);
    }

    private static byte[]? ResampleMercatorToGeographicPng(
        SKImage mercatorImage,
        CogMercatorExtent mercatorExtent,
        RasterMapRenderInput renderInput)
    {
        var width = renderInput.Width;
        var height = renderInput.Height;
        using var outputSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var geographic = renderInput.Extent;
        var latSpan = geographic.MaxY - geographic.MinY;
        var lonSpan = geographic.MaxX - geographic.MinX;
        var mercSpanX = mercatorExtent.XMax - mercatorExtent.XMin;
        var mercSpanY = mercatorExtent.YMax - mercatorExtent.YMin;
        if (outputSurface is null || latSpan <= 0 || lonSpan <= 0 || mercSpanX <= 0 || mercSpanY <= 0)
        {
            return null;
        }

        outputSurface.Canvas.Clear(SKColors.Transparent);
        var (srcLeft, srcRight, dstLeft, dstRight) = ComputeGeographicHorizontalSpan(geographic, mercatorExtent, width);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);

        for (var row = 0; row < height; row++)
        {
            var topLat = geographic.MaxY - (row / (double)height * latSpan);
            var bottomLat = geographic.MaxY - ((row + 1) / (double)height * latSpan);
            if (bottomLat >= MaxMercatorLatitude || topLat <= -MaxMercatorLatitude)
            {
                continue;
            }

            var (_, topMercY) = WebMercatorMath.LonLatToWebMercator(0d, Math.Clamp(topLat, -MaxMercatorLatitude, MaxMercatorLatitude));
            var (_, bottomMercY) = WebMercatorMath.LonLatToWebMercator(0d, Math.Clamp(bottomLat, -MaxMercatorLatitude, MaxMercatorLatitude));
            var srcTop = Math.Clamp((float)((mercatorExtent.YMax - topMercY) / mercSpanY * height), 0f, height - 1e-3f);
            var srcBottom = Math.Clamp((float)((mercatorExtent.YMax - bottomMercY) / mercSpanY * height), srcTop + 1e-3f, height);

            outputSurface.Canvas.DrawImage(
                mercatorImage,
                new SKRect(srcLeft, srcTop, srcRight, srcBottom),
                new SKRect(dstLeft, row, dstRight, row + 1),
                sampling);
        }

        using var snapshot = outputSurface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return encoded?.ToArray();
    }

    private static (float SrcLeft, float SrcRight, float DstLeft, float DstRight) ComputeGeographicHorizontalSpan(
        SkiaMapRenderer.RenderExtent geographic,
        CogMercatorExtent mercatorExtent,
        int width)
    {
        var lonSpan = geographic.MaxX - geographic.MinX;
        var mercSpanX = mercatorExtent.XMax - mercatorExtent.XMin;
        var clampedMinLon = Math.Clamp(geographic.MinX, -180d, 180d);
        var clampedMaxLon = Math.Clamp(geographic.MaxX, -180d, 180d);
        var (clampedLeftMercX, _) = WebMercatorMath.LonLatToWebMercator(clampedMinLon, 0d);
        var (clampedRightMercX, _) = WebMercatorMath.LonLatToWebMercator(clampedMaxLon, 0d);
        return (
            (float)((clampedLeftMercX - mercatorExtent.XMin) / mercSpanX * width),
            (float)((clampedRightMercX - mercatorExtent.XMin) / mercSpanX * width),
            (float)((clampedMinLon - geographic.MinX) / lonSpan * width),
            (float)((clampedMaxLon - geographic.MinX) / lonSpan * width));
    }

    private static SKImage? DecodeCogTileImage(byte[] data, CogMetadata? metadata)
    {
        if (metadata is not null && CanDecodeRawCogSamples(metadata))
        {
            var rgba = CogTileEncoder.DecodeToRgba8888(data, metadata);
            if (rgba is null)
            {
                return null;
            }

            var info = new SKImageInfo(metadata.TileWidth, metadata.TileHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            return SKImage.FromPixelCopy(info, rgba);
        }

        return SKImage.FromEncodedData(data);
    }

    private static bool CanDecodeRawCogSamples(CogMetadata metadata)
        => metadata.Compression != "JPEG" && CogTileEncoder.CanEncodeDisplaySamples(metadata);

    private static bool IsCogServingEntitled(HttpContext context)
        => context.RequestServices.GetService<ILicenseEntitlementService>()?.CheckEntitlement(CogEntitlementKey).IsActive ?? true;

    private static IResult CreateCogEntitlementError(HttpContext context)
        => StandardErrorHelpers.CreatePaymentRequired(
            context,
            "COG Serving requires an active Pro entitlement. Install a license that includes 'raster.cloud-cog-serving'.",
            ["entitlement: " + CogEntitlementKey]);

    private static List<CogTileAddress> CoverCogRegistration(
        CogRegistration registration,
        CogMercatorExtent canvas,
        double resolution)
    {
        var metadata = registration.Metadata!;
        var zooms = ServableCogZooms(metadata);
        if (IntersectMercator(canvas, metadata.Extent) is not { } covered || zooms.Length == 0)
        {
            return [];
        }

        var needed = NeededCogZoom(resolution, metadata.TileWidth);
        var zoom = zooms.Where(candidate => candidate >= needed).DefaultIfEmpty(zooms[^1]).Min();
        var tiles = CoverMercatorExtent(covered, zoom, MaxCogMapTiles);
        foreach (var coarser in zooms.Where(candidate => candidate < zoom).OrderDescending())
        {
            if (tiles.Count <= MaxCogMapTiles)
            {
                break;
            }

            tiles = CoverMercatorExtent(covered, coarser, MaxCogMapTiles);
        }

        return tiles;
    }

    private static int ChooseFallbackCogZoom(CogMercatorExtent extent, double resolution)
    {
        var zoom = Math.Min(NeededCogZoom(resolution, 256), 18);
        while (zoom > 0 && CoverMercatorExtent(extent, zoom, MaxFallbackCogTiles).Count > MaxFallbackCogTiles)
        {
            zoom--;
        }

        return zoom;
    }

    private static CogMercatorExtent? IntersectMercator(CogMercatorExtent canvas, RasterExtent rasterExtent)
    {
        var xMin = Math.Max(canvas.XMin, rasterExtent.XMin);
        var yMin = Math.Max(canvas.YMin, rasterExtent.YMin);
        var xMax = Math.Min(canvas.XMax, rasterExtent.XMax);
        var yMax = Math.Min(canvas.YMax, rasterExtent.YMax);
        return xMax > xMin && yMax > yMin ? new CogMercatorExtent(xMin, yMin, xMax, yMax) : null;
    }

    private static int[] ServableCogZooms(CogMetadata metadata)
    {
        IEnumerable<int> widths = metadata.OverviewLevels.Length > 0
            ? metadata.OverviewLevels.Select(static overview => overview.Width)
            : [metadata.Width];
        return widths
            .Select(width => GridZoomForWidth(metadata, width))
            .OfType<int>()
            .Distinct()
            .Order()
            .ToArray();
    }

    private static int? GridZoomForWidth(CogMetadata metadata, int overviewWidth)
    {
        if (overviewWidth <= 0)
        {
            return null;
        }

        var tileSpan = (metadata.Extent.XMax - metadata.Extent.XMin) / overviewWidth * metadata.TileWidth;
        var zoom = Math.Log2(CogWorldSpan / tileSpan);
        var rounded = (int)Math.Round(zoom);
        return Math.Abs(zoom - rounded) < CogEdgeTolerance && rounded is >= 0 and <= TileMath.MaxSupportedZoomLevel
            ? rounded
            : null;
    }

    private static int NeededCogZoom(double resolution, int tileWidth)
        => (int)Math.Clamp(
            Math.Ceiling(Math.Log2(CogWorldSpan / (tileWidth * resolution)) - 1e-9),
            0,
            TileMath.MaxSupportedZoomLevel);

    private static List<CogTileAddress> CoverMercatorExtent(CogMercatorExtent extent, int zoom, int maxTiles)
    {
        var count = 1 << zoom;
        var span = CogWorldSpan / count;
        var origin = CogWorldSpan / 2;
        var minX = Math.Clamp((int)Math.Floor(((extent.XMin + origin) / span) + CogEdgeTolerance), 0, count - 1);
        var maxX = Math.Clamp((int)Math.Ceiling(((extent.XMax + origin) / span) - CogEdgeTolerance) - 1, 0, count - 1);
        var minY = Math.Clamp((int)Math.Floor(((origin - extent.YMax) / span) + CogEdgeTolerance), 0, count - 1);
        var maxY = Math.Clamp((int)Math.Ceiling(((origin - extent.YMin) / span) - CogEdgeTolerance) - 1, 0, count - 1);
        var xCount = (long)maxX - minX + 1;
        var yCount = (long)maxY - minY + 1;
        if (xCount <= 0 || yCount <= 0)
        {
            return [];
        }

        var cappedCount = xCount > maxTiles || yCount > maxTiles || (xCount * yCount) > maxTiles
            ? maxTiles + 1
            : (int)(xCount * yCount);
        var tiles = new List<CogTileAddress>(cappedCount);
        for (var y = minY; y <= maxY && tiles.Count < cappedCount; y++)
        {
            for (var x = minX; x <= maxX && tiles.Count < cappedCount; x++)
            {
                tiles.Add(new CogTileAddress(zoom, x, y));
            }
        }

        return tiles;
    }
}
