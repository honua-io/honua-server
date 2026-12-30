// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

// An exportImage on a layer whose imagery is only registered cloud COGs: the publication the COGs
// are bound to, the request (bbox and bboxSR in Web Mercator) and its parsed export query.
internal sealed record ImageServerCogExportRequest(ImageServerCogLayer Layer, ExportImageRequest Request, RasterQuery Query)
{
    public long[]? LockRasterIds { get; init; }
}

// The composed image, or the refusal the request gets instead.
internal sealed record ImageServerCogExportResult(RasterResult? Image, IResult? Refusal);

// Composes exportImage from the same pinned, decoded tiles the tile route serves, so a dynamic
// ImageryLayer draws a COG-only layer. Only EPSG:3857 COGs aligned to the GoogleMapsCompatible
// grid take part; each COG is read at its overview whose zoom is closest to (and not
// coarser than) the requested resolution, over the part of the canvas it covers, and resampled.
// Failed, refused, or undecodable tiles fail the export request rather than returning a silently
// partial image; tiles the resolver returns as null (outside the COG footprint) remain transparent.
internal static class ImageServerCogExport
{
    internal const int MaxTiles = 64;
    internal const double WorldSpan = 2 * Math.PI * 6378137d;
    private const int MaxParallelReads = 8;
    private const int DefaultOutputDimension = 400;
    private const double EdgeTolerance = 1e-6;

    // null unless the layer's imagery is only scanned COGs: the caller keeps its raster_data answer.
    public static async Task<ImageServerCogExportResult?> TryRenderAsync(
        HttpContext context, ImageServerCogExportRequest request, CancellationToken cancellationToken)
    {
        var resolver = context.RequestServices.GetService<ICogTileResolver>();
        var registrations = resolver is null
            ? []
            : (await ImageServerCogRasters.ListCogOnlyAsync(context, request.Layer, cancellationToken).ConfigureAwait(false))
                .Where(registration => CogSupportMatrix.IsOnWebMercatorGrid(registration.Metadata!))
                .ToArray();
        if (registrations.Length == 0)
        {
            return null;
        }

        var (renderSpec, refusal) = ResolveRenderSpecAndRefusal(context, request, resolver!);
        if (refusal is not null)
        {
            return new ImageServerCogExportResult(null, refusal);
        }

        registrations = ApplyLockFilter(registrations, request.LockRasterIds);
        if (registrations.Length == 0)
        {
            return new ImageServerCogExportResult(null, StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer."));
        }

        var canvas = CogCanvas.Create(request, registrations);
        if (canvas.Reads.Count > MaxTiles)
        {
            return new ImageServerCogExportResult(null, StandardErrorHelpers.CreateBadRequest(context,
                $"The export needs more than {MaxTiles} COG tile reads; request a smaller extent or size."));
        }

        return await RenderCanvasAsync(context, (resolver!, canvas, request.Query, renderSpec), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ImageServerCogExportResult> RenderCanvasAsync(
        HttpContext context,
        (ICogTileResolver Resolver, CogCanvas Canvas, RasterQuery Query, RasterRenderSpec? RenderSpec) plan,
        CancellationToken cancellationToken)
    {
        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(ImageServerCogExport).FullName!)
            ?? NullLogger.Instance;
        var source = new CogTileSource(plan.Resolver, logger) { RenderSpec = plan.RenderSpec };
        var batch = await source.ReadBatchAsync(plan.Canvas.Reads, cancellationToken).ConfigureAwait(false);
        if (DescribeReadFailure(context, batch) is { } readError)
        {
            return new ImageServerCogExportResult(null, readError);
        }

        var image = Compose(plan.Canvas, batch.Tiles, plan.Query);
        return image is null
            ? new ImageServerCogExportResult(null, CreateUnavailable(context))
            : new ImageServerCogExportResult(image, null);
    }

    internal static IResult? DescribeReadFailure(HttpContext context, CogTileReadBatch batch)
    {
        if (batch.Refusal is { } refused)
        {
            if (refused.Lookup.AdmissionDenial is { } denial)
            {
                return RasterAdmissionHttpResults.ToHttpResult(context, denial);
            }

            if (refused.Lookup.Failure is { } failure)
            {
                var error = failure.IsUnsupportedMedia
                    ? new StandardErrorResponse(StatusCodes.Status415UnsupportedMediaType, "Unsupported Media Type", failure.Message)
                    : StandardErrorResponse.BadRequest(failure.Message);
                return StandardErrorResponseFormatter.FormatError(
                    context,
                    error,
                    new ErrorResponseFormatterOptions { MachineCode = failure.Code });
            }

            return CreateUnavailable(context);
        }

        return batch.ReadFailed ? CreateUnavailable(context) : null;
    }

    private static IResult CreateUnavailable(HttpContext context)
        => StandardErrorHelpers.CreateServiceUnavailable(context, "The layer's COG imagery could not be read.");

    private static CogRegistration[] ApplyLockFilter(CogRegistration[] registrations, long[]? lockIds)
    {
        if (lockIds is null)
        {
            return registrations;
        }

        var byId = registrations.ToDictionary(static r => r.Id);
        return lockIds.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
    }

    private static (RasterRenderSpec? RenderSpec, IResult? Refusal) ResolveRenderSpecAndRefusal(
        HttpContext context,
        ImageServerCogExportRequest request,
        ICogTileResolver resolver)
    {
        if (!ImageServerCogRasters.IsEntitled(context))
        {
            return (null, ImageServerCogRasters.PaymentRequired(context));
        }

        var (renderSpec, ruleRefusal) = TryMapCogRenderSpec(context, request, resolver);
        if (ruleRefusal is not null)
        {
            return (null, ruleRefusal);
        }

        var unsupported = renderSpec is null
            ? Unsupported(request)
            : UnsupportedWithMappedRenderSpec(request);
        return unsupported is null ? (renderSpec, null) : (null, StandardErrorHelpers.CreateNotImplemented(context, unsupported));
    }

    private static (RasterRenderSpec? Spec, IResult? Refusal) TryMapCogRenderSpec(
        HttpContext context,
        ImageServerCogExportRequest request,
        ICogTileResolver resolver)
    {
        if (string.IsNullOrWhiteSpace(request.Request.RenderingRule)
            || !string.IsNullOrWhiteSpace(request.Request.BandIds)
            || resolver is not IRenderedCogTileResolver)
        {
            return (null, null);
        }

        var mapped = ImageServerRenderingRuleMapper.TryMapJson(request.Request.RenderingRule);
        return mapped.Status switch
        {
            ImageServerRenderingRuleSpecStatus.Invalid =>
                (null, StandardErrorHelpers.CreateBadRequest(context, mapped.Reason ?? "Invalid renderingRule.")),
            ImageServerRenderingRuleSpecStatus.Mapped =>
                (mapped.Spec is { IsDefault: false } spec ? spec : null, null),
            _ =>
                (null, StandardErrorHelpers.CreateNotImplemented(context, mapped.Reason ?? "renderingRule is not applied to cloud COG layers.")),
        };
    }

    // The tile route hands out raw/jpeg tiles in Web Mercator, so that is what composes.
    internal static string? Unsupported(ImageServerCogExportRequest request)
    {
        var query = request.Query;
        if (query.Bands is { Length: > 0 } || query.Stretch is not null || query.Colormap is not null
            || query.BandArithmetic is not null || query.Terrain is not null || query.RenderingClip is not null)
        {
            return "renderingRule and bandIds are not applied to cloud COG layers.";
        }

        return UnsupportedFormatOrSrid(request);
    }

    private static string? UnsupportedWithMappedRenderSpec(ImageServerCogExportRequest request)
    {
        var query = request.Query;
        if (!string.IsNullOrWhiteSpace(request.Request.BandIds) || query.Terrain is not null || query.RenderingClip is not null)
        {
            return "renderingRule and bandIds are not applied to cloud COG layers.";
        }

        return UnsupportedFormatOrSrid(request);
    }

    private static string? UnsupportedFormatOrSrid(ImageServerCogExportRequest request)
    {
        var query = request.Query;
        if (query.OutputFormat is not (RasterFormat.PNG or RasterFormat.JPEG))
        {
            return "Cloud COG layers export png or jpg; pixel blocks and TIFF read raster_data only.";
        }

        var bboxSrid = SpatialReferenceHelpers.TryParseSrid(request.Request.BboxSr);
        return IsWebMercator(bboxSrid) && IsWebMercator(query.OutputSrid)
            ? null
            : "Cloud COG layers export in Web Mercator; use bboxSR and imageSR 3857 (102100 is the same system).";
    }

    internal static bool IsWebMercator(int? srid) => srid is null || SpatialReferenceExtensions.IsWebMercatorSrid(srid.Value);

    internal static bool CanDraw(CogRegistration registration)
        => registration.Metadata is { } metadata
            && CogSupportMatrix.IsOnWebMercatorGrid(metadata)
            && (metadata.Compression == "JPEG" || CanDecodeRawSamples(metadata))
            && CogCanvas.ServableZooms([registration]).Length > 0;

    internal static bool CanDecodeRawSamples(CogMetadata metadata)
        => metadata.Compression != "JPEG" && CogTileEncoder.CanEncodeDisplaySamples(metadata);

    // Later registrations are drawn first so the first registration holding a pixel wins, as in
    // the tile route's layer lookup; transparent (NoData) pixels let the next COG show through.
    private static RasterResult? Compose(CogCanvas canvas, ConcurrentDictionary<TileRead, TilePixels> tiles, RasterQuery query)
    {
        var imageInfo = new SKImageInfo(canvas.Width, canvas.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(imageInfo);
        EnsureAllocated(surface, $"Failed to allocate Skia surface ({canvas.Width}x{canvas.Height}).");
        surface.Canvas.Clear(SKColors.Transparent);
        var sampling = query.ResamplingAlgorithm == ResamplingAlgorithm.NearestNeighbor
            ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
            : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);

        foreach (var read in canvas.Reads.Reverse())
        {
            if (!tiles.TryGetValue(read, out var pixels))
            {
                continue;
            }

            using var image = DecodeTileImage(pixels, read.Registration.Metadata!);
            if (image is null)
            {
                return null;
            }

            surface.Canvas.DrawImage(image, canvas.Destination(read.Tile), sampling);
        }

        return EncodeComposedSurface(surface, canvas, query);
    }

    private static RasterResult EncodeComposedSurface(SKSurface surface, CogCanvas canvas, RasterQuery query)
    {
        var jpeg = query.OutputFormat == RasterFormat.JPEG;
        using var snapshot = surface.Snapshot();
        EnsureAllocated(snapshot, "Failed to snapshot composed COG export surface.");
        using var encoded = snapshot.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, query.Quality ?? 80);
        EnsureAllocated(encoded, "Failed to encode composed COG export image.");
        return new RasterResult
        {
            Data = encoded.ToArray(),
            ContentType = jpeg ? "image/jpeg" : "image/png",
            Width = canvas.Width,
            Height = canvas.Height,
            BandCount = 4,
            Srid = 3857,
            Extent = canvas.Extent,
        };
    }

    private static void EnsureAllocated(object? value, string message)
    {
        if (value is null)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static SKImage? DecodeTileImage(TilePixels pixels, CogMetadata metadata)
        => pixels.Format == RasterFormat.Raw
            ? CreateImageFromRawSamples(pixels.Data, metadata)
            : SKImage.FromEncodedData(pixels.Data);

    // Converts decoded chunky samples via the shared CogTileEncoder RGBA8888 pipeline without PNG encode+decode.
    private static SKImage? CreateImageFromRawSamples(byte[] samples, CogMetadata metadata)
    {
        var rgba = CogTileEncoder.DecodeToRgba8888(samples, metadata);
        if (rgba is null)
        {
            return null;
        }

        var info = new SKImageInfo(metadata.TileWidth, metadata.TileHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        return SKImage.FromPixelCopy(info, rgba);
    }

    internal readonly record struct TileAddress(int Z, int X, int Y);

    // One grid tile of one COG; Order is the registration's position in store order.
    internal sealed record TileRead(int Order, CogRegistration Registration, TileAddress Tile);

    internal sealed record TilePixels(byte[] Data, RasterFormat Format);

    internal sealed record CogTileReadBatch(ConcurrentDictionary<TileRead, TilePixels> Tiles)
    {
        public CogTileRefusedException? Refusal { get; init; }

        public bool ReadFailed { get; init; }
    }

    // Reads tiles through the tile route's resolver. Each COG's first tile is read alone so its
    // metadata scan is cached before the rest are read in parallel. Format overrides the rendered
    // tile format (statistics read raw samples).
    internal sealed record CogTileSource(ICogTileResolver Resolver, ILogger Logger)
    {
        public RasterFormat? Format { get; init; }

        public RasterRenderSpec? RenderSpec { get; init; }

        public async Task<ConcurrentDictionary<TileRead, TilePixels>> ReadAllAsync(IReadOnlyList<TileRead> reads, CancellationToken cancellationToken)
            => (await ReadBatchAsync(reads, cancellationToken).ConfigureAwait(false)).Tiles;

        public async Task<CogTileReadBatch> ReadBatchAsync(IReadOnlyList<TileRead> reads, CancellationToken cancellationToken)
        {
            var collector = new TileBatchCollector();
            var firsts = reads.GroupBy(read => read.Order).Select(group => group.First()).ToArray();
            foreach (var first in firsts)
            {
                await ReadIntoAsync(collector, first, cancellationToken).ConfigureAwait(false);
            }

            await Parallel.ForEachAsync(
                reads.Except(firsts),
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelReads, CancellationToken = cancellationToken },
                (read, token) => new ValueTask(ReadIntoAsync(collector, read, token))).ConfigureAwait(false);
            return collector.ToBatch();
        }

        private async Task ReadIntoAsync(TileBatchCollector collector, TileRead read, CancellationToken cancellationToken)
        {
            var data = await TryReadAsync(collector, read, cancellationToken).ConfigureAwait(false);
            if (data is not null)
            {
                collector.Tiles[read] = data;
            }
        }

        // JPEG COGs leave the tile route as image/jpeg only; raw-decodable COGs request Raw to avoid
        // redundant PNG encode+decode cycles; any other codec falls back to PNG.
        private async Task<TilePixels?> TryReadAsync(TileBatchCollector collector, TileRead read, CancellationToken cancellationToken)
        {
            var metadata = read.Registration.Metadata!;
            if (RenderSpec is { IsDefault: false } renderSpec && Resolver is IRenderedCogTileResolver renderedResolver)
            {
                return await TryReadRenderedAsync(collector, (read, renderedResolver, renderSpec), cancellationToken)
                    .ConfigureAwait(false);
            }

            var format = Format ?? (metadata.Compression == "JPEG"
                ? RasterFormat.JPEG
                : CanDecodeRawSamples(metadata) ? RasterFormat.Raw : RasterFormat.PNG);
            try
            {
                var result = await Resolver.GetTileAsync(read.Registration, read.Tile.Z, read.Tile.Y, read.Tile.X, format, cancellationToken)
                    .ConfigureAwait(false);
                if (result is null && Format is null && format == RasterFormat.Raw)
                {
                    // Tiles along the edge and off-grid overviews are not stored as such; they are drawn as reprojected images.
                    result = await Resolver.GetTileAsync(read.Registration, read.Tile.Z, read.Tile.Y, read.Tile.X, RasterFormat.PNG, cancellationToken)
                        .ConfigureAwait(false);
                    format = RasterFormat.PNG;
                }

                return result is { Data.Length: > 0 } found ? new TilePixels(found.Data, format) : null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                collector.RecordFailure(ex);
                ImageServerLog.CogTileReadSkipped(Logger, ex, read.Registration.Id, read.Tile.Z, read.Tile.Y, read.Tile.X);
                return null;
            }
        }

        private async Task<TilePixels?> TryReadRenderedAsync(
            TileBatchCollector collector,
            (TileRead Read, IRenderedCogTileResolver Resolver, RasterRenderSpec Spec) target,
            CancellationToken cancellationToken)
        {
            var read = target.Read;
            try
            {
                var request = new RenderedCogTileRequest
                {
                    Registration = read.Registration,
                    Level = read.Tile.Z,
                    Row = read.Tile.Y,
                    Col = read.Tile.X,
                    Format = RasterFormat.PNG,
                    RenderSpec = target.Spec,
                };
                var result = await target.Resolver.GetRenderedTileAsync(request, cancellationToken).ConfigureAwait(false);
                return result is { Data.Length: > 0 } found ? new TilePixels(found.Data, RasterFormat.PNG) : null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                collector.RecordFailure(ex);
                ImageServerLog.CogTileReadSkipped(Logger, ex, read.Registration.Id, read.Tile.Z, read.Tile.Y, read.Tile.X);
                return null;
            }
        }

        private sealed class TileBatchCollector
        {
            private CogTileRefusedException? _refusal;
            private volatile bool _readFailed;

            public ConcurrentDictionary<TileRead, TilePixels> Tiles { get; } = new();

            public void RecordFailure(Exception exception)
            {
                if (exception is CogTileRefusedException refused && refused.Lookup.IsRefused)
                {
                    Interlocked.CompareExchange(ref _refusal, refused, null);
                    return;
                }

                _readFailed = true;
            }

            public CogTileReadBatch ToBatch() => new(Tiles)
            {
                Refusal = Volatile.Read(ref _refusal),
                ReadFailed = _readFailed,
            };
        }
    }

    // The output canvas in Web Mercator and the COG tiles that cover it.
    internal sealed record CogCanvas(RasterExtent Extent, int Width, int Height)
    {
        public required IReadOnlyList<TileRead> Reads { get; init; }

        public static CogCanvas Create(ImageServerCogExportRequest request, CogRegistration[] registrations)
        {
            var extent = RequestedExtent(request.Request.Bbox, registrations);
            var width = request.Query.OutputWidth ?? DefaultOutputDimension;
            var height = request.Query.OutputHeight ?? DefaultOutputDimension;
            var resolution = Math.Max((extent.XMax - extent.XMin) / width, (extent.YMax - extent.YMin) / height);
            var reads = registrations
                .SelectMany((registration, order) => CoverRegistration(registration, extent, resolution)
                    .Select(tile => new TileRead(order, registration, tile)))
                .ToArray();
            return new CogCanvas(extent, width, height) { Reads = reads };
        }

        public SKRect Destination(TileAddress tile)
        {
            var bounds = TileMath.GetTileBounds(tile.X, tile.Y, tile.Z);
            var scaleX = Width / (Extent.XMax - Extent.XMin);
            var scaleY = Height / (Extent.YMax - Extent.YMin);
            return new SKRect(
                (float)((bounds.XMin - Extent.XMin) * scaleX),
                (float)((Extent.YMax - bounds.YMax) * scaleY),
                (float)((bounds.XMax - Extent.XMin) * scaleX),
                (float)((Extent.YMax - bounds.YMin) * scaleY));
        }

        private static List<TileAddress> CoverRegistration(CogRegistration registration, RasterExtent canvas, double resolution)
        {
            var zooms = ServableZooms([registration]);
            if (Intersect(canvas, registration.Metadata!.Extent) is not { } covered || zooms.Length == 0)
            {
                return [];
            }

            var zoom = ChooseZoom(zooms, NeededZoom(resolution, registration.Metadata.TileWidth));
            var tiles = Cover(covered, zoom);
            foreach (var coarser in zooms.Where(candidate => candidate < zoom).OrderDescending())
            {
                if (tiles.Count <= MaxTiles)
                {
                    break;
                }

                tiles = Cover(covered, coarser);
            }

            return tiles;
        }

        private static RasterExtent RequestedExtent(string? bbox, CogRegistration[] registrations)
        {
            if (!string.IsNullOrEmpty(bbox)
                && RasterParsingHelpers.TryParseBoundingBox(bbox, out var minX, out var minY, out var maxX, out var maxY))
            {
                return new RasterExtent { XMin = minX, YMin = minY, XMax = maxX, YMax = maxY, Srid = 3857 };
            }

            var extents = registrations.Select(registration => registration.Metadata!.Extent).ToArray();
            return new RasterExtent
            {
                XMin = extents.Min(extent => extent.XMin),
                YMin = extents.Min(extent => extent.YMin),
                XMax = extents.Max(extent => extent.XMax),
                YMax = extents.Max(extent => extent.YMax),
                Srid = 3857,
            };
        }

        private static RasterExtent? Intersect(RasterExtent a, RasterExtent b)
        {
            var intersection = new RasterExtent
            {
                XMin = Math.Max(a.XMin, b.XMin),
                YMin = Math.Max(a.YMin, b.YMin),
                XMax = Math.Min(a.XMax, b.XMax),
                YMax = Math.Min(a.YMax, b.YMax),
                Srid = 3857,
            };
            return intersection.XMax > intersection.XMin && intersection.YMax > intersection.YMin ? intersection : null;
        }

        // Each overview whose tiles are exactly one grid tile is served at that zoom.
        internal static int[] ServableZooms(CogRegistration[] registrations)
            => registrations
                .SelectMany(registration => OverviewWidths(registration.Metadata!)
                    .Select(width => GridZoom(registration.Metadata!, width)))
                .OfType<int>()
                .Distinct()
                .Order()
                .ToArray();

        private static IEnumerable<int> OverviewWidths(CogMetadata metadata)
            => metadata.OverviewLevels.Length > 0
                ? metadata.OverviewLevels.Select(overview => overview.Width)
                : [metadata.Width];

        private static int? GridZoom(CogMetadata metadata, int overviewWidth)
        {
            var tileSpan = (metadata.Extent.XMax - metadata.Extent.XMin) / overviewWidth * metadata.TileWidth;
            var zoom = Math.Log2(WorldSpan / tileSpan);
            var rounded = (int)Math.Round(zoom);
            return overviewWidth > 0 && Math.Abs(zoom - rounded) < EdgeTolerance && rounded is >= 0 and <= TileMath.MaxSupportedZoomLevel
                ? rounded
                : null;
        }

        internal static int NeededZoom(double resolution, int tileWidth)
        {
            if (double.IsNaN(resolution) || tileWidth <= 0)
            {
                return 0;
            }

            if (resolution <= 0d)
            {
                return resolution == 0d ? TileMath.MaxSupportedZoomLevel : 0;
            }

            var zoom = Math.Ceiling(Math.Log2(WorldSpan / (tileWidth * resolution)) - 1e-9);
            return double.IsNaN(zoom) || zoom <= 0d
                ? 0
                : zoom >= TileMath.MaxSupportedZoomLevel
                    ? TileMath.MaxSupportedZoomLevel
                    : (int)zoom;
        }

        internal static int ChooseZoom(int[] zooms, int needed)
            => zooms.Where(zoom => zoom >= needed).DefaultIfEmpty(zooms[^1]).Min();

        internal static List<TileAddress> Cover(RasterExtent extent, int zoom)
        {
            var count = 1 << zoom;
            var span = WorldSpan / count;
            var origin = WorldSpan / 2;
            var minX = FirstTile((extent.XMin + origin) / span, count);
            var maxX = LastTile((extent.XMax + origin) / span, count);
            var minY = FirstTile((origin - extent.YMax) / span, count);
            var maxY = LastTile((origin - extent.YMin) / span, count);
            var xCount = (long)maxX - minX + 1;
            var yCount = (long)maxY - minY + 1;
            if (xCount <= 0 || yCount <= 0)
            {
                return [];
            }

            var cappedCount = xCount > MaxTiles || yCount > MaxTiles || (xCount * yCount) > MaxTiles
                ? MaxTiles + 1
                : (int)(xCount * yCount);
            var tiles = new List<TileAddress>(cappedCount);
            for (var y = minY; y <= maxY && tiles.Count < cappedCount; y++)
            {
                for (var x = minX; x <= maxX && tiles.Count < cappedCount; x++)
                {
                    tiles.Add(new TileAddress(zoom, x, y));
                }
            }

            return tiles;
        }

        private static int FirstTile(double position, int count)
            => TileMath.ClampToTileIndex(Math.Floor(position + EdgeTolerance), count);

        private static int LastTile(double position, int count)
            => TileMath.ClampToTileIndex(Math.Ceiling(position - EdgeTolerance) - 1d, count);
    }
}
