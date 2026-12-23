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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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

    internal readonly record struct CogTileAddress(int Z, int X, int Y);

    private readonly record struct CogTileRead(int Order, CogRegistration? Registration, CogTileAddress Tile);

    internal sealed record CogMercatorExtent
    {
        public required double XMin { get; init; }
        public required double YMin { get; init; }
        public required double XMax { get; init; }
        public required double YMax { get; init; }
    }

    private readonly record struct CogMapComposeInput
    {
        public required CogMercatorExtent MercatorExtent { get; init; }
        public required RasterMapRenderInput RenderInput { get; init; }
        public required IReadOnlyList<CogTileRead> Reads { get; init; }
        public required ConcurrentDictionary<CogTileRead, byte[]> Tiles { get; init; }
    }

    private sealed class CogTileReadTarget(ICogTileResolver resolver, ILogger logger)
    {
        private int _failedReads;

        public ICogTileResolver Resolver => resolver;

        public ConcurrentDictionary<CogTileRead, byte[]> Tiles { get; } = new();

        public bool EveryReadFailed(int readCount) => Volatile.Read(ref _failedReads) == readCount;

        public void RecordFailure(CogTileRead read, Exception exception)
        {
            Interlocked.Increment(ref _failedReads);
            OgcClassicLog.CogTileReadForMapFailed(logger, read.Registration!.Id, read.Tile.Z, read.Tile.Y, read.Tile.X, exception);
        }
    }

    private static async Task<RasterMapRenderResult> TryRenderCogMapLayerAsync(
        HttpContext context,
        RasterMapRenderInput input,
        CancellationToken cancellationToken)
    {
        var cogResolver = context.RequestServices.GetService<ICogTileResolver>();
        var lookupLayerId = cogResolver is null ? null : ResolveBoundCogLayerId(input.Snapshot, input.PublicationId);
        if (lookupLayerId is null || await HasPostGisRastersAsync(context, lookupLayerId.Value, cancellationToken).ConfigureAwait(false))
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
        return registrations.Length > 0
            ? await RenderFromRegisteredCogsAsync(context, (cogResolver!, registrations, mercatorExtent, input), cancellationToken).ConfigureAwait(false)
            : await RenderFromFallbackCogResolverAsync(context, (cogResolver!, lookupLayerId.Value, mercatorExtent, input), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasPostGisRastersAsync(HttpContext context, int layerId, CancellationToken cancellationToken)
        => context.RequestServices.GetService<IRasterStore>() is { } rasterStore
            && await rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken).ConfigureAwait(false) is not null;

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

        var scanned = (await cogStore.ListByLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false))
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

    private static int? ResolveBoundCogLayerId(MetadataV2GraphSnapshot? snapshot, string? publicationId)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(publicationId) ||
            !snapshot.Index.PublicationsById.TryGetValue(publicationId, out var publication))
        {
            return null;
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(publication);
        return storageLayerId is { } lookupLayerId &&
            CogPublicationBinding.Resolve(snapshot, lookupLayerId)?.Metadata.Id == publicationId
            ? lookupLayerId
            : null;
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

    internal static async Task<RasterMapRenderResult> RenderFromRegisteredCogsAsync(
        HttpContext context,
        (ICogTileResolver Resolver, CogRegistration[] Registrations, CogMercatorExtent Extent, RasterMapRenderInput Input) plan,
        CancellationToken cancellationToken)
    {
        if (!IsCogServingEntitled(context))
        {
            return new RasterMapRenderResult(null, CreateCogEntitlementError(context));
        }

        var reads = CoverRegisteredCogs(plan.Registrations, plan.Extent, plan.Input);
        if (reads.Length == 0)
        {
            return default;
        }

        if (reads.Length > MaxCogMapTiles)
        {
            return new RasterMapRenderResult(null, CreateTooManyCogReadsError(context));
        }

        var target = new CogTileReadTarget(plan.Resolver, CreateCogMapLogger(context));
        await ReadRegisteredCogTilesAsync(target, reads, cancellationToken).ConfigureAwait(false);
        if (target.EveryReadFailed(reads.Length))
        {
            return new RasterMapRenderResult(null, StandardErrorHelpers.CreateServiceUnavailable(
                context, "The layer's COG imagery could not be read."));
        }

        return target.Tiles.IsEmpty
            ? default
            : new RasterMapRenderResult(ComposeCogMapPng(new CogMapComposeInput
            {
                MercatorExtent = plan.Extent,
                RenderInput = plan.Input,
                Reads = reads,
                Tiles = target.Tiles
            }), null);
    }

    private static CogTileRead[] CoverRegisteredCogs(
        CogRegistration[] registrations,
        CogMercatorExtent extent,
        RasterMapRenderInput input)
    {
        var resolution = ComputeMercatorResolution(extent, input);
        return registrations
            .SelectMany((registration, order) => CoverCogRegistration(registration, extent, resolution)
                .Select(tile => new CogTileRead(order, registration, tile)))
            .ToArray();
    }

    private static IResult CreateTooManyCogReadsError(HttpContext context) =>
        StandardErrorHelpers.CreatePayloadTooLarge(
            context,
            $"The map needs more than {MaxCogMapTiles} COG tile reads; request a smaller extent.");

    private static ILogger CreateCogMapLogger(HttpContext context) =>
        context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(OgcClassicRasterSupport))
            ?? NullLogger.Instance;

    private static async Task<RasterMapRenderResult> RenderFromFallbackCogResolverAsync(
        HttpContext context,
        (ICogTileResolver Resolver, int LayerId, CogMercatorExtent Extent, RasterMapRenderInput Input) plan,
        CancellationToken cancellationToken)
    {
        var zoom = ChooseFallbackCogZoom(plan.Extent, ComputeMercatorResolution(plan.Extent, plan.Input));
        var reads = CoverMercatorExtent(plan.Extent, zoom, MaxFallbackCogTiles)
            .Select(static tile => new CogTileRead(0, null, tile))
            .ToArray();
        if (reads.Length == 0 || reads.Length > MaxFallbackCogTiles)
        {
            return default;
        }

        var (tiles, error) = await ReadFallbackCogTilesAsync(context, (plan.Resolver, plan.LayerId, reads), cancellationToken)
            .ConfigureAwait(false);
        if (error is not null || tiles.IsEmpty)
        {
            return new RasterMapRenderResult(null, error);
        }

        var bytes = ComposeCogMapPng(new CogMapComposeInput
        {
            MercatorExtent = plan.Extent,
            RenderInput = plan.Input,
            Reads = reads,
            Tiles = tiles
        });
        return new RasterMapRenderResult(bytes, null);
    }

    private static async Task<(ConcurrentDictionary<CogTileRead, byte[]> Tiles, IResult? Error)> ReadFallbackCogTilesAsync(
        HttpContext context,
        (ICogTileResolver Resolver, int LayerId, CogTileRead[] Reads) request,
        CancellationToken cancellationToken)
    {
        var tiles = new ConcurrentDictionary<CogTileRead, byte[]>();
        foreach (var read in request.Reads)
        {
            var lookup = await request.Resolver.GetTileForLayerAsync(
                new CogLayerTileRequest
                {
                    LayerId = request.LayerId,
                    Level = read.Tile.Z,
                    Row = read.Tile.Y,
                    Col = read.Tile.X,
                    Format = RasterFormat.PNG,
                },
                cancellationToken)
                .ConfigureAwait(false);
            if (lookup.EditionGateHit)
            {
                return (tiles, CreateCogEntitlementError(context));
            }

            if (CogTileRefusalHttpResults.TryCreate(context, lookup) is { } refusal)
            {
                return (tiles, refusal);
            }

            if (lookup.Result is { Data.Length: > 0 } found)
            {
                tiles[read] = found.Data;
            }
        }

        return (tiles, null);
    }

    private static double ComputeMercatorResolution(CogMercatorExtent extent, RasterMapRenderInput input)
        => Math.Max((extent.XMax - extent.XMin) / input.Width, (extent.YMax - extent.YMin) / input.Height);

    private static async Task<CogMercatorExtent?> ResolveMercatorExtentAsync(
        HttpContext context,
        RasterMapRenderInput input,
        CancellationToken cancellationToken)
    {
        var extent = input.Extent;
        if (SpatialReferenceExtensions.IsWebMercatorSrid(input.RequestSrid))
        {
            return new CogMercatorExtent { XMin = extent.MinX, YMin = extent.MinY, XMax = extent.MaxX, YMax = extent.MaxY };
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
            return new CogMercatorExtent { XMin = minX, YMin = minY, XMax = maxX, YMax = maxY };
        }

        var transformed = await RasterMapRenderingPipeline.TryTransformExtentAsync(
            context, extent, input.RequestSrid, 3857, cancellationToken).ConfigureAwait(false);
        return transformed.IsSuccess
            ? new CogMercatorExtent
            {
                XMin = transformed.Extent.MinX,
                YMin = transformed.Extent.MinY,
                XMax = transformed.Extent.MaxX,
                YMax = transformed.Extent.MaxY
            }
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
            if (result is { Data.Length: > 0 } found)
            {
                target.Tiles[read] = found.Data;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            target.RecordFailure(read, ex);
        }
    }

    private static byte[]? ComposeCogMapPng(CogMapComposeInput compose)
    {
        var info = new SKImageInfo(compose.RenderInput.Width, compose.RenderInput.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        DrawCogTilesOntoSurface(surface.Canvas, compose);
        using var snapshot = surface.Snapshot();
        if (!GeographicSridClassifier.IsGeographicSrid(compose.RenderInput.RequestSrid))
        {
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
            return encoded.ToArray();
        }

        return ResampleMercatorToGeographicPng(snapshot, compose.MercatorExtent, compose.RenderInput);
    }

    private static void DrawCogTilesOntoSurface(SKCanvas canvas, CogMapComposeInput compose)
    {
        canvas.Clear(SKColors.Transparent);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        var scaleX = compose.RenderInput.Width / (compose.MercatorExtent.XMax - compose.MercatorExtent.XMin);
        var scaleY = compose.RenderInput.Height / (compose.MercatorExtent.YMax - compose.MercatorExtent.YMin);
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
            canvas.DrawImage(image, destination, sampling);
        }
    }
}
