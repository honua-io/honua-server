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

    private readonly record struct CogTileRead(int Order, CogRegistration? Registration, CogTileAddress Tile)
    {
        // Null for reprojected tiles, which arrive as finished PNG images.
        public CogMetadata? StoredLayout
            => Registration?.Metadata is { } metadata && CogSupportMatrix.IsOnWebMercatorGrid(metadata) ? metadata : null;
    }

    // RawLayout describes unencoded samples; null for finished images.
    private sealed record CogTilePixels(byte[] Data, CogMetadata? RawLayout);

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
        public required ConcurrentDictionary<CogTileRead, CogTilePixels> Tiles { get; init; }
        public required ILogger Logger { get; init; }
        public ProjectedWarpGrid? WarpGrid { get; init; }
    }

    private readonly record struct CogMapDrawOutcome(int DrawnCount, int DecodeFailures)
    {
        public bool OnlyFailed => DrawnCount == 0 && DecodeFailures > 0;
    }

    private sealed class CogTileReadTarget(ICogTileResolver resolver, ILogger logger)
    {
        private volatile bool _hasFailedRead;
        private volatile CogTileRefusedException? _refusal;
        private volatile CogTileRefusedException? _undrawable;

        public ICogTileResolver Resolver => resolver;

        public ConcurrentDictionary<CogTileRead, CogTilePixels> Tiles { get; } = new();

        // A file nobody can draw must not hide the others; any other refusal would leave holes in the map.
        public CogTileRefusedException? Refusal => _refusal ?? (Tiles.IsEmpty ? _undrawable : null);

        // Tiles beyond the edge of a file are empty even when storage is down, so one failure is enough.
        public bool OnlyFailed => Tiles.IsEmpty && _hasFailedRead;

        public void RecordRefusal(CogTileRead read, CogTileRefusedException refused)
        {
            if (refused.Lookup.Failure is { IsUnsupportedMedia: true })
            {
                _undrawable = refused;
                OgcClassicLog.CogTileReadForMapFailed(logger, read.Registration!.Id, read.Tile.Z, read.Tile.Y, read.Tile.X, refused);
                return;
            }

            _refusal = refused;
        }

        public void RecordFailure(CogTileRead read, Exception exception)
        {
            _hasFailedRead = true;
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

        ProjectedWarpGrid? warpGrid = null;
        CogMercatorExtent? mercatorExtent;
        if (RequiresProjectedWarp(input.RequestSrid))
        {
            warpGrid = await TryBuildProjectedWarpGridAsync(context, input, cancellationToken).ConfigureAwait(false);
            mercatorExtent = warpGrid?.MercatorExtent;
        }
        else
        {
            mercatorExtent = await ResolveMercatorExtentAsync(context, input, cancellationToken).ConfigureAwait(false);
        }

        if (mercatorExtent is null)
        {
            return default;
        }

        var registrations = await ListScannedCogsAsync(context, lookupLayerId.Value, cancellationToken)
            .ConfigureAwait(false);
        return registrations.Length > 0
            ? await RenderFromRegisteredCogsCoreAsync(context, (cogResolver!, registrations, mercatorExtent, input, warpGrid), cancellationToken).ConfigureAwait(false)
            : await RenderFromFallbackCogResolverAsync(context, (cogResolver!, lookupLayerId.Value, mercatorExtent, input, warpGrid), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasPostGisRastersAsync(HttpContext context, int layerId, CancellationToken cancellationToken)
        => context.RequestServices.GetService<IRasterStore>() is { } rasterStore
            && await rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken).ConfigureAwait(false) is not null;

    internal static Task<ResolvedExtent?> TryResolveCogExtentAsync(
        HttpContext context,
        int storageLayerId,
        CancellationToken cancellationToken)
        => TryResolveCogExtentCoreAsync(context, storageLayerId, cancellationToken);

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

    private static async Task<CogRegistration[]> ListScannedCogsAsync(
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
            .Where(static reg => reg.Metadata is { Width: > 0, Height: > 0, Srid: > 0 })
            .ToArray();
    }

    internal static Task<RasterMapRenderResult> RenderFromRegisteredCogsAsync(
        HttpContext context,
        (ICogTileResolver Resolver, CogRegistration[] Registrations, CogMercatorExtent Extent, RasterMapRenderInput Input) plan,
        CancellationToken cancellationToken)
        => RenderFromRegisteredCogsCoreAsync(
            context, (plan.Resolver, plan.Registrations, plan.Extent, plan.Input, null), cancellationToken);

    private static async Task<RasterMapRenderResult> RenderFromRegisteredCogsCoreAsync(
        HttpContext context,
        (ICogTileResolver Resolver, CogRegistration[] Registrations, CogMercatorExtent Extent, RasterMapRenderInput Input, ProjectedWarpGrid? WarpGrid) plan,
        CancellationToken cancellationToken)
    {
        if (!IsCogServingEntitled(context))
        {
            return new RasterMapRenderResult(null, CreateCogEntitlementError(context));
        }

        var reads = await CoverRegisteredCogsAsync(context, (plan.Registrations, plan.Extent, plan.Input), cancellationToken).ConfigureAwait(false);
        if (reads.Length == 0)
        {
            return default;
        }

        if (reads.Length > MaxCogMapTiles)
        {
            if (plan.Registrations.All(static cog => !CogSupportMatrix.IsOnWebMercatorGrid(cog.Metadata!)))
            {
                return await RenderFromFallbackCogResolverAsync(
                    context, (plan.Resolver, plan.Registrations[0].LayerId, plan.Extent, plan.Input, plan.WarpGrid), cancellationToken).ConfigureAwait(false);
            }

            return new RasterMapRenderResult(null, CreateTooManyCogReadsError(context));
        }

        var logger = CreateCogMapLogger(context);
        var target = new CogTileReadTarget(plan.Resolver, logger);
        await ReadRegisteredCogTilesAsync(target, reads, cancellationToken).ConfigureAwait(false);
        if (DescribeUnreadableMap(context, target) is { } error)
        {
            return new RasterMapRenderResult(null, error);
        }

        if (target.Tiles.IsEmpty)
        {
            return default;
        }

        return await ComposeCogMapAsync(
            context,
            new CogMapComposeInput
            {
                MercatorExtent = plan.Extent,
                RenderInput = plan.Input,
                Reads = reads,
                Tiles = target.Tiles,
                Logger = logger,
                WarpGrid = plan.WarpGrid,
            },
            cancellationToken).ConfigureAwait(false);
    }

    // Null when the tiles that were read make a map, or when the files hold nothing here.
    private static IResult? DescribeUnreadableMap(HttpContext context, CogTileReadTarget target)
    {
        if (target.Refusal is { } refused && CogTileRefusalHttpResults.TryCreate(context, refused.Lookup) is { } refusal)
        {
            return refusal;
        }

        return target.OnlyFailed
            ? CreateUnreadableCogImageryError(context)
            : null;
    }

    private static IResult CreateUnreadableCogImageryError(HttpContext context) =>
        StandardErrorHelpers.CreateServiceUnavailable(context, "The layer's COG imagery could not be read.");

    private static IResult CreateTooManyCogReadsError(HttpContext context) =>
        StandardErrorHelpers.CreatePayloadTooLarge(
            context,
            $"The map needs more than {MaxCogMapTiles} COG tile reads; request a smaller extent.");

    private static ILogger CreateCogMapLogger(HttpContext context) =>
        context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(OgcClassicRasterSupport))
            ?? NullLogger.Instance;

    private static async Task<RasterMapRenderResult> RenderFromFallbackCogResolverAsync(
        HttpContext context,
        (ICogTileResolver Resolver, int LayerId, CogMercatorExtent Extent, RasterMapRenderInput Input, ProjectedWarpGrid? WarpGrid) plan,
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

        return await ComposeCogMapAsync(
            context,
            new CogMapComposeInput
            {
                MercatorExtent = plan.Extent,
                RenderInput = plan.Input,
                Reads = reads,
                Tiles = tiles,
                Logger = CreateCogMapLogger(context),
                WarpGrid = plan.WarpGrid,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(ConcurrentDictionary<CogTileRead, CogTilePixels> Tiles, IResult? Error)> ReadFallbackCogTilesAsync(
        HttpContext context,
        (ICogTileResolver Resolver, int LayerId, CogTileRead[] Reads) request,
        CancellationToken cancellationToken)
    {
        var tiles = new ConcurrentDictionary<CogTileRead, CogTilePixels>();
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
                tiles[read] = new CogTilePixels(found.Data, null);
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

    private static async Task<RasterMapRenderResult> ComposeCogMapAsync(
        HttpContext context,
        CogMapComposeInput compose,
        CancellationToken cancellationToken)
    {
        var warpGrid = compose.WarpGrid;
        if (warpGrid is null && RequiresProjectedWarp(compose.RenderInput.RequestSrid))
        {
            warpGrid = await TryBuildProjectedWarpGridAsync(context, compose.RenderInput, cancellationToken)
                .ConfigureAwait(false);
            if (warpGrid is null)
            {
                return default;
            }
        }

        var canvasWidth = warpGrid?.MercatorWidth ?? compose.RenderInput.Width;
        var canvasHeight = warpGrid?.MercatorHeight ?? compose.RenderInput.Height;
        var info = new SKImageInfo(canvasWidth, canvasHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var outcome = DrawCogTilesOntoSurface(surface.Canvas, compose, (canvasWidth, canvasHeight));
        if (outcome.OnlyFailed)
        {
            return new RasterMapRenderResult(null, CreateUnreadableCogImageryError(context));
        }

        using var snapshot = surface.Snapshot();
        return new RasterMapRenderResult(EncodeComposedCogSnapshot(snapshot, compose, warpGrid), null);
    }

    private static byte[]? EncodeComposedCogSnapshot(
        SKImage snapshot,
        CogMapComposeInput compose,
        ProjectedWarpGrid? warpGrid)
    {
        if (warpGrid is not null)
        {
            return WarpMercatorImageToProjectedPng(snapshot, compose.MercatorExtent, warpGrid);
        }
        if (!GeographicSridClassifier.IsGeographicSrid(compose.RenderInput.RequestSrid))
        {
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
            return encoded.ToArray();
        }

        return ResampleMercatorToGeographicPng(snapshot, compose.MercatorExtent, compose.RenderInput);
    }

    private static CogMapDrawOutcome DrawCogTilesOntoSurface(
        SKCanvas canvas,
        CogMapComposeInput compose,
        (int Width, int Height) canvasSize)
    {
        canvas.Clear(SKColors.Transparent);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        var scaleX = canvasSize.Width / (compose.MercatorExtent.XMax - compose.MercatorExtent.XMin);
        var scaleY = canvasSize.Height / (compose.MercatorExtent.YMax - compose.MercatorExtent.YMin);
        var drawn = 0;
        var decodeFailures = 0;
        foreach (var read in compose.Reads.Reverse())
        {
            if (!compose.Tiles.TryGetValue(read, out var pixels))
            {
                continue;
            }

            using var image = DecodeCogTileImage(pixels.Data, pixels.RawLayout);
            if (image is null)
            {
                LogCogTileDecodeFailure(compose, read);
                decodeFailures++;
                continue;
            }

            var bounds = TileMath.GetTileBounds(read.Tile.X, read.Tile.Y, read.Tile.Z);
            var destination = new SKRect(
                (float)((bounds.XMin - compose.MercatorExtent.XMin) * scaleX),
                (float)((compose.MercatorExtent.YMax - bounds.YMax) * scaleY),
                (float)((bounds.XMax - compose.MercatorExtent.XMin) * scaleX),
                (float)((compose.MercatorExtent.YMax - bounds.YMin) * scaleY));
            canvas.DrawImage(image, destination, sampling);
            drawn++;
        }

        return new CogMapDrawOutcome(drawn, decodeFailures);
    }

    private static void LogCogTileDecodeFailure(CogMapComposeInput compose, CogTileRead read)
    {
        if (read.Registration is { } registration)
        {
            OgcClassicLog.CogTileDecodeForMapFailed(compose.Logger, registration.Id, read.Tile.Z, read.Tile.Y, read.Tile.X);
            return;
        }

        OgcClassicLog.CogTileDecodeForLayerMapFailed(compose.Logger, compose.RenderInput.StorageLayerId, read.Tile.Z, read.Tile.Y, read.Tile.X);
    }
}
