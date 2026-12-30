// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

// An identify point on a layer whose imagery is only registered cloud COGs.
internal sealed record ImageServerCogIdentifyRequest(ImageServerCogLayer Layer, double X, double Y)
{
    public int? Srid { get; init; }

    // A renderingRule asks for the rendered value; COG pixels are raw samples only.
    public bool HasRenderingRule { get; init; }

    public long[]? LockRasterIds { get; init; }
}

// The COG that answered (described as a raster) with its pixel, or the refusal instead.
internal sealed record ImageServerCogIdentifyResult(RasterInfo? Raster, PixelValueResult? Pixel, IResult? Refusal);

// Reads the pixel under a point from the finest grid-aligned tile of the first registered COG
// covering it, through the tile route's pinned resolver as raw samples. JPEG COGs are lossy and
// leave the resolver only as JPEG, so they have no sample to report.
internal static class ImageServerCogIdentify
{
    // null when the layer is not COG-only or no readable COG covers the point: the caller answers
    // its NoData document.
    public static async Task<ImageServerCogIdentifyResult?> TryReadAsync(
        HttpContext context, ImageServerCogIdentifyRequest request, CancellationToken cancellationToken)
    {
        var points = await ImageServerCogPoints.OpenAsync(context, request.Layer, cancellationToken).ConfigureAwait(false);
        if (points is null)
        {
            return null;
        }

        return points.Refuse(request) is { } refusal
            ? new ImageServerCogIdentifyResult(null, null, refusal)
            : await points.ReadAsync(request, cancellationToken).ConfigureAwait(false);
    }

    // An absent sr is the service's own reference, Web Mercator for these layers. The reference is
    // checked before coverage, because a point in another reference never lands inside a Web
    // Mercator extent.
    internal static string? Unsupported(ImageServerCogIdentifyRequest request)
        => !ImageServerCogExport.IsWebMercator(request.Srid)
            ? "Identify on cloud COG layers takes a Web Mercator point; use sr 3857 (102100 is the same system)."
            : request.HasRenderingRule
                ? "renderingRule is not applied to cloud COG layers; identify reports their raw samples."
                : null;

    internal readonly record struct CogPixelRead(PixelValueResult? Pixel, IResult? Refusal);

    // The first COG holding data at the point wins, as export draws it; when every covering COG
    // holds NoData there, the first one reports it.
    internal static async Task<ImageServerCogIdentifyResult?> ReadFirstWithDataAsync(
        CogPixelReader reader, CogRegistration[] registrations, CancellationToken cancellationToken)
    {
        ImageServerCogIdentifyResult? noData = null;
        foreach (var registration in registrations)
        {
            var read = await reader.TryReadAsync(registration, cancellationToken).ConfigureAwait(false);
            if (read.Refusal is not null)
            {
                return new ImageServerCogIdentifyResult(null, null, read.Refusal);
            }

            var result = read.Pixel is null ? null : new ImageServerCogIdentifyResult(ImageServerCogRasters.Describe(registration), read.Pixel, null);
            if (read.Pixel is { HasData: true })
            {
                return result;
            }

            noData ??= result;
        }

        return noData;
    }

    internal static bool Covers(CogMetadata metadata, ImageServerCogIdentifyRequest request)
        => metadata.Srid == 3857 && metadata.Compression != "JPEG" && metadata.PlanarConfiguration == 1
            && request.X >= metadata.Extent.XMin && request.X < metadata.Extent.XMax
            && request.Y > metadata.Extent.YMin && request.Y <= metadata.Extent.YMax;

    internal sealed record CogPixelReader(ICogTileResolver Resolver, ImageServerCogIdentifyRequest Request)
    {
        public required HttpContext Context { get; init; }

        public required ILogger Logger { get; init; }

        public ICogWarpedReader? WarpedReader { get; init; }

        public IReadOnlyDictionary<long, RasterExtent>? WarpedFootprints { get; init; }

        public async Task<CogPixelRead> TryReadAsync(CogRegistration registration, CancellationToken cancellationToken)
        {
            var metadata = registration.Metadata!;
            if (metadata.Srid != 3857)
            {
                return await TryReadWarpedPixelAsync(registration, cancellationToken).ConfigureAwait(false);
            }

            if (ImageServerCogExport.CogCanvas.ServableZooms([registration]) is not [.., var zoom])
            {
                return default;
            }

            var tile = TileAt(Request.X, Request.Y, zoom);
            var (raw, refusal) = await TryReadRawAsync(registration, tile, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                return new CogPixelRead(null, refusal);
            }

            var bounds = TileMath.GetTileBounds(tile.X, tile.Y, zoom);
            var column = Math.Clamp((int)((Request.X - bounds.XMin) / (bounds.XMax - bounds.XMin) * metadata.TileWidth), 0, metadata.TileWidth - 1);
            var row = Math.Clamp((int)((bounds.YMax - Request.Y) / (bounds.YMax - bounds.YMin) * metadata.TileHeight), 0, metadata.TileHeight - 1);
            var bands = raw is { } result ? ReadBands(result.Data, metadata, (row * metadata.TileWidth) + column) : null;
            return new CogPixelRead(bands is null ? null : Pixel(registration, Request, bands), null);
        }

        private async Task<CogPixelRead> TryReadWarpedPixelAsync(CogRegistration registration, CancellationToken cancellationToken)
        {
            var metadata = registration.Metadata!;
            if (WarpedReader is null || WarpedFootprints is null || !WarpedFootprints.TryGetValue(registration.Id, out var footprint))
            {
                return default;
            }

            var zoom = EstimateWarpedZoom(footprint, metadata);
            var tile = TileAt(Request.X, Request.Y, zoom);
            var (warped, refusal) = await TryReadWarpedTileAsync(registration, tile, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                return new CogPixelRead(null, refusal);
            }

            if (warped?.Block is not { } block)
            {
                return default;
            }

            var bounds = TileMath.GetTileBounds(tile.X, tile.Y, zoom);
            var column = Math.Clamp((int)((Request.X - bounds.XMin) / (bounds.XMax - bounds.XMin) * block.Width), 0, block.Width - 1);
            var row = Math.Clamp((int)((bounds.YMax - Request.Y) / (bounds.YMax - bounds.YMin) * block.Height), 0, block.Height - 1);
            var pixelIndex = (row * block.Width) + column;
            var bands = ReadWarpedBands(block, pixelIndex);
            return new CogPixelRead(bands is null ? null : Pixel(registration, Request, bands), null);
        }

        private async Task<(WarpedTileReadResult? Result, IResult? Refusal)> TryReadWarpedTileAsync(
            CogRegistration registration, ImageServerCogExport.TileAddress tile, CancellationToken cancellationToken)
        {
            try
            {
                var request = new WarpedTileReadRequest
                {
                    Registration = registration,
                    Window = new RasterWindowRequest
                    {
                        Target = new RasterWindowTileTarget
                        {
                            TileMatrixSetId = "WebMercatorQuad",
                            TileMatrix = tile.Z,
                            TileRow = tile.Y,
                            TileCol = tile.X,
                        },
                        TileSize = 256,
                        Resampling = RasterResampling.Nearest,
                    },
                };
                var result = await WarpedReader!.ReadTileAsync(request, cancellationToken).ConfigureAwait(false);
                var refusal = DescribeWarpedFailure(result);
                return refusal is not null ? (null, refusal) : (result, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                ImageServerLog.CogTileReadSkipped(Logger, ex, registration.Id, tile.Z, tile.Y, tile.X);
                return (null, DescribeReadException(ex));
            }
        }

        private async Task<(RasterResult? Result, IResult? Refusal)> TryReadRawAsync(
            CogRegistration registration, ImageServerCogExport.TileAddress tile, CancellationToken cancellationToken)
        {
            try
            {
                return (await Resolver.GetTileAsync(registration, tile.Z, tile.Y, tile.X, RasterFormat.Raw, cancellationToken).ConfigureAwait(false), null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                ImageServerLog.CogTileReadSkipped(Logger, ex, registration.Id, tile.Z, tile.Y, tile.X);
                return (null, DescribeReadException(ex));
            }
        }

        private IResult? DescribeWarpedFailure(WarpedTileReadResult result)
        {
            if (result.AdmissionDenial is null && result.Failure is null && !result.ReadFailed)
            {
                return null;
            }

            var lookup = new CogTileLookup(null, false)
            {
                AdmissionDenial = result.AdmissionDenial,
                Failure = result.Failure,
                ReadFailed = result.ReadFailed,
            };
            return ImageServerCogExport.DescribeReadFailure(
                Context,
                new ImageServerCogExport.CogTileReadBatch(new())
                {
                    Refusal = lookup.IsRefused ? new CogTileRefusedException(lookup) : null,
                    ReadFailed = result.ReadFailed,
                });
        }

        private IResult DescribeReadException(Exception exception)
        {
            var refused = exception as CogTileRefusedException;
            var batch = new ImageServerCogExport.CogTileReadBatch(new())
            {
                Refusal = refused is { Lookup.IsRefused: true } ? refused : null,
                ReadFailed = refused is not { Lookup.IsRefused: true },
            };
            return ImageServerCogExport.DescribeReadFailure(Context, batch)!;
        }
    }

    private static int EstimateWarpedZoom(RasterExtent footprint, CogMetadata metadata)
    {
        var pixelSize = Math.Max(
            (footprint.XMax - footprint.XMin) / Math.Max(1, metadata.Width),
            (footprint.YMax - footprint.YMin) / Math.Max(1, metadata.Height));
        if (!double.IsFinite(pixelSize) || pixelSize <= 0)
        {
            return 0;
        }

        return Math.Clamp((int)Math.Ceiling(Math.Log2(ImageServerCogExport.WorldSpan / (256.0 * pixelSize))), 0, 22);
    }

    private static double[]? ReadWarpedBands(RasterBlock block, int pixelIndex)
    {
        if (pixelIndex < 0 || pixelIndex >= block.Mask.Length || block.Bands.Count == 0)
        {
            return null;
        }

        var bands = new double[block.Bands.Count];
        var isMasked = block.Mask[pixelIndex] == 0;
        for (var band = 0; band < block.Bands.Count; band++)
        {
            bands[band] = isMasked ? double.NaN : block.Bands[band][pixelIndex];
        }

        return bands;
    }

    private static ImageServerCogExport.TileAddress TileAt(double x, double y, int zoom)
    {
        var count = 1 << zoom;
        var span = ImageServerCogExport.WorldSpan / count;
        var origin = ImageServerCogExport.WorldSpan / 2;
        return new ImageServerCogExport.TileAddress(
            zoom,
            Math.Clamp((int)Math.Floor((x + origin) / span), 0, count - 1),
            Math.Clamp((int)Math.Floor((origin - y) / span), 0, count - 1));
    }

    internal readonly record struct BandReadSpec(CogMetadata Metadata, int PixelIndex);

    // Samples are chunky (band-interleaved) in the file's byte order, as the tile decoder leaves them.
    internal static double[]? ReadBands(byte[] samples, CogMetadata metadata, int pixelIndex)
    {
        var result = new double[metadata.BandCount];
        return TryReadBands(samples, new BandReadSpec(metadata, pixelIndex), result) ? result : null;
    }

    internal static bool TryReadBands(ReadOnlySpan<byte> samples, BandReadSpec spec, Span<double> destination)
    {
        var metadata = spec.Metadata;
        var bytesPerSample = metadata.BitsPerSample / 8;
        var bandCount = metadata.BandCount;
        var offset = (long)spec.PixelIndex * bandCount * bytesPerSample;
        if (bytesPerSample is not (1 or 2 or 4 or 8)
            || destination.Length < bandCount
            || offset < 0
            || offset + ((long)bandCount * bytesPerSample) > samples.Length)
        {
            return false;
        }

        var baseOffset = (int)offset;
        for (var band = 0; band < bandCount; band++)
        {
            destination[band] = ReadSample(samples.Slice(baseOffset + (band * bytesPerSample), bytesPerSample), metadata);
        }

        return true;
    }

    private static double ReadSample(ReadOnlySpan<byte> sample, CogMetadata metadata)
    {
        Span<byte> ordered = stackalloc byte[sample.Length];
        sample.CopyTo(ordered);
        if (metadata.IsLittleEndian != BitConverter.IsLittleEndian)
        {
            ordered.Reverse();
        }

        return metadata.PixelType switch
        {
            "uint8" => ordered[0],
            "int8" => (sbyte)ordered[0],
            "uint16" => BitConverter.ToUInt16(ordered),
            "int16" => BitConverter.ToInt16(ordered),
            "uint32" => BitConverter.ToUInt32(ordered),
            "int32" => BitConverter.ToInt32(ordered),
            "float32" => BitConverter.ToSingle(ordered),
            "float64" => BitConverter.ToDouble(ordered),
            _ => double.NaN,
        };
    }

    // Bands are numbered from 1 and a band holding the COG's NoData (or non-finite sample) is null,
    // as raster_data identify reports them; the pixel has data when any band does.
    private static PixelValueResult Pixel(CogRegistration registration, ImageServerCogIdentifyRequest request, double[] bands)
    {
        var parsedNoData = CogNoData.ParseFinite(registration.Metadata!);
        var hasNoData = parsedNoData.HasValue;
        var noData = parsedNoData.GetValueOrDefault();
        var values = new Dictionary<int, object?>(bands.Length);
        var hasData = false;
        for (var band = 0; band < bands.Length; band++)
        {
            var sample = bands[band];
            var isMissing = !double.IsFinite(sample) || (hasNoData && CogNoData.Matches(sample, noData));
            values[band + 1] = isMissing ? null : sample;
            hasData |= !isMissing;
        }

        return new PixelValueResult
        {
            X = request.X,
            Y = request.Y,
            Srid = 3857,
            HasData = hasData,
            BandValues = values,
            ContributingRasterIds = hasData ? [registration.Id] : [],
        };
    }
}

// The COG-only registrations of a layer, resolved once per request so getSamples can read many
// points without listing them again for each one.
internal sealed class ImageServerCogPoints
{
    private readonly HttpContext _context;
    private readonly ICogTileResolver _resolver;
    private readonly CogRegistration[] _registrations;
    private readonly ILogger _logger;
    private readonly ICogWarpedReader? _warpedReader;
    private readonly ICogFootprintTransformer? _footprints;

    private ImageServerCogPoints(HttpContext context, ICogTileResolver resolver, CogRegistration[] registrations)
    {
        _context = context;
        _resolver = resolver;
        _registrations = registrations;
        _logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(ImageServerCogIdentify).FullName!)
            ?? NullLogger.Instance;
        _warpedReader = context.RequestServices.GetService<ICogWarpedReader>();
        _footprints = context.RequestServices.GetService<ICogFootprintTransformer>();
    }

    // null when the layer is not COG-only (or COG serving is not installed).
    public static async Task<ImageServerCogPoints?> OpenAsync(HttpContext context, ImageServerCogLayer layer, CancellationToken cancellationToken)
    {
        var resolver = context.RequestServices.GetService<ICogTileResolver>();
        var registrations = resolver is null
            ? []
            : await ImageServerCogRasters.ListCogOnlyAsync(context, layer, cancellationToken).ConfigureAwait(false);
        return registrations.Length == 0 ? null : new ImageServerCogPoints(context, resolver!, registrations);
    }

    // 501 for a reference or rendering the COG samples cannot answer, 402 without the entitlement.
    public IResult? Refuse(ImageServerCogIdentifyRequest request)
        => ImageServerCogIdentify.Unsupported(request) is { } unsupported
            ? StandardErrorHelpers.CreateNotImplemented(_context, unsupported)
            : ImageServerCogRasters.IsEntitled(_context) ? null : ImageServerCogRasters.PaymentRequired(_context);

    // null when no readable COG covers the point.
    public async Task<ImageServerCogIdentifyResult?> ReadAsync(ImageServerCogIdentifyRequest request, CancellationToken cancellationToken)
    {
        IEnumerable<CogRegistration> candidates = _registrations;
        if (request.LockRasterIds is { } lockIds)
        {
            var byId = _registrations.ToDictionary(static r => r.Id);
            candidates = lockIds.Distinct().Where(byId.ContainsKey).Select(id => byId[id]);
        }

        var (covering, warpedFootprints) = await FindCoveringAsync(candidates, request, cancellationToken).ConfigureAwait(false);
        return covering.Length == 0
            ? null
            : await ImageServerCogIdentify.ReadFirstWithDataAsync(
                new ImageServerCogIdentify.CogPixelReader(_resolver, request)
                {
                    Context = _context,
                    Logger = _logger,
                    WarpedReader = _warpedReader,
                    WarpedFootprints = warpedFootprints,
                },
                covering,
                cancellationToken).ConfigureAwait(false);
    }

    private async Task<(CogRegistration[] Covering, Dictionary<long, RasterExtent> WarpedFootprints)> FindCoveringAsync(
        IEnumerable<CogRegistration> candidates,
        ImageServerCogIdentifyRequest request,
        CancellationToken cancellationToken)
    {
        var covering = new List<CogRegistration>();
        var warpedFootprints = new Dictionary<long, RasterExtent>();
        foreach (var registration in candidates)
        {
            var metadata = registration.Metadata!;
            if (metadata.Compression == "JPEG" || metadata.PlanarConfiguration != 1)
            {
                continue;
            }

            if (await TryMatchFootprintAsync(metadata, request, cancellationToken).ConfigureAwait(false) is not { } footprint)
            {
                continue;
            }

            if (metadata.Srid != 3857)
            {
                warpedFootprints[registration.Id] = footprint;
            }

            covering.Add(registration);
        }

        return (covering.ToArray(), warpedFootprints);
    }

    private async Task<RasterExtent?> TryMatchFootprintAsync(
        CogMetadata metadata,
        ImageServerCogIdentifyRequest request,
        CancellationToken cancellationToken)
    {
        if (metadata.Srid == 3857)
        {
            return ImageServerCogIdentify.Covers(metadata, request) ? metadata.Extent : null;
        }

        if (_warpedReader is null || _footprints is null)
        {
            return null;
        }

        var footprint = await _footprints
            .TransformFootprintAsync(metadata.Extent with { Srid = metadata.Srid }, 3857, cancellationToken)
            .ConfigureAwait(false);
        return footprint is { } transformed && ContainsPoint(transformed, request) ? transformed : null;
    }

    private static bool ContainsPoint(RasterExtent extent, ImageServerCogIdentifyRequest request)
        => request.X >= extent.XMin && request.X < extent.XMax
            && request.Y > extent.YMin && request.Y <= extent.YMax;
}

// One getSamples point in its own reference.
internal readonly record struct ImageServerCogSamplePoint(double X, double Y, int? Srid);

// Samples many points of one request from a COG-only layer. The registrations are resolved on the
// first point that raster_data does not answer, so an ordinary raster_data layer never reaches the
// COG store, and each point's own reference is checked.
internal sealed class ImageServerCogSampler(HttpContext context, ImageServerCogLayer layer)
{
    public long[]? LockRasterIds { get; init; }

    private bool _opened;
    private ImageServerCogPoints? _points;

    // null when the layer is not COG-only or no readable COG covers the point.
    public async Task<ImageServerCogIdentifyResult?> ReadAsync(ImageServerCogSamplePoint point, CancellationToken cancellationToken)
    {
        if (!_opened)
        {
            _points = await ImageServerCogPoints.OpenAsync(context, layer, cancellationToken).ConfigureAwait(false);
            _opened = true;
        }

        var request = new ImageServerCogIdentifyRequest(layer, point.X, point.Y) { Srid = point.Srid, LockRasterIds = LockRasterIds };
        if (_points is null)
        {
            return null;
        }

        return _points.Refuse(request) is { } refusal
            ? new ImageServerCogIdentifyResult(null, null, refusal)
            : await _points.ReadAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
