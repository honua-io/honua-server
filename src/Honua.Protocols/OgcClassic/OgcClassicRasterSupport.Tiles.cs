// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using SkiaSharp;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    private enum RasterTileGridMode
    {
        WebMercatorQuad,
        Windowed
    }

    internal readonly record struct RasterTileRequest
    {
        public required int StorageLayerId { get; init; }
        public required string PublicationId { get; init; }
        public MetadataV2GraphSnapshot? Snapshot { get; init; }
        public required int TileMatrix { get; init; }
        public required int TileRow { get; init; }
        public required int TileCol { get; init; }
        public TileGridKind? BuiltInGrid { get; init; }
        public GridGeometry? CustomGrid { get; init; }
    }

    private readonly record struct TileGridSpec
    {
        public required string TileMatrixSetId { get; init; }
        public required TileBounds Bounds { get; init; }
        public required int Srid { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required RasterTileGridMode Mode { get; init; }
    }

    private readonly record struct PostGisTileFetch
    {
        public required IRasterStore RasterStore { get; init; }
        public required RasterTileRequest Request { get; init; }
        public required RasterInfo[] SelectedRasters { get; init; }
        public required TileGridSpec TileSpec { get; init; }
    }

    internal static async Task<RasterTileRenderResult> RenderRasterTileAsync(
        HttpContext context,
        RasterTileRequest request,
        CancellationToken cancellationToken)
    {
        var tileSpec = ResolveTileGridSpec(request);
        var (renderLease, renderError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireCombinedRenderLeaseAsync(
                context,
                ("ogc-classic.raster-tile", tileSpec.Width, tileSpec.Height),
                (null, cancellationToken))
            .ConfigureAwait(false);
        if (renderError is not null)
        {
            return RasterTileRenderResult.Failure(renderError);
        }

        await using var renderScope = renderLease;

        var postgisTile = await TryRenderPostGisTileAsync(context, (request, tileSpec), cancellationToken)
            .ConfigureAwait(false);
        if (postgisTile is not null)
        {
            return postgisTile.Value;
        }

        var cogTile = await TryRenderCogTileAsync(context, (request, tileSpec.TileMatrixSetId), cancellationToken).ConfigureAwait(false);
        if (cogTile is not null)
        {
            return cogTile.Value;
        }

        return CreateTransparentTile(tileSpec.Width, tileSpec.Height);
    }

    private static TileGridSpec ResolveTileGridSpec(RasterTileRequest request)
    {
        if (request.CustomGrid is { } custom)
        {
            var bounds = custom.GetTileBounds(request.TileCol, request.TileRow, request.TileMatrix)
                ?? throw new ArgumentOutOfRangeException(nameof(request), "Requested level is not part of the tile matrix set.");
            return new TileGridSpec
            {
                TileMatrixSetId = custom.Id,
                Bounds = bounds,
                Srid = custom.Srid,
                Width = custom.TileWidth,
                Height = custom.TileHeight,
                Mode = RasterTileGridMode.Windowed
            };
        }

        if (request.BuiltInGrid == TileGridKind.WorldCrs84Quad)
        {
            return new TileGridSpec
            {
                TileMatrixSetId = TileMatrixSetRegistry.WorldCrs84QuadId,
                Bounds = TileMath.GetTileBoundsGeographic(request.TileCol, request.TileRow, request.TileMatrix),
                Srid = GeographicTileSrid,
                Width = TileSize,
                Height = TileSize,
                Mode = RasterTileGridMode.Windowed
            };
        }

        return new TileGridSpec
        {
            TileMatrixSetId = TileMatrixSetRegistry.WebMercatorQuadId,
            Bounds = TileMath.GetTileBounds(request.TileCol, request.TileRow, request.TileMatrix),
            Srid = TileSrid,
            Width = TileSize,
            Height = TileSize,
            Mode = RasterTileGridMode.WebMercatorQuad
        };
    }

    private static async Task<RasterTileRenderResult?> TryRenderPostGisTileAsync(
        HttpContext context,
        (RasterTileRequest Request, TileGridSpec TileSpec) tileContext,
        CancellationToken cancellationToken)
    {
        var rasterStore = context.RequestServices.GetService<IRasterStore>();
        if (rasterStore is null)
        {
            return null;
        }

        var bounds = tileContext.TileSpec.Bounds;
        var envelopeWkb = CreateEnvelopeWkb(new Envelope(bounds.XMin, bounds.XMax, bounds.YMin, bounds.YMax));
        var selectedRasters = await rasterStore.QueryRastersAsync(
            tileContext.Request.StorageLayerId,
            new RasterSelectionQuery { Geometry = envelopeWkb, GeometrySrid = tileContext.TileSpec.Srid },
            cancellationToken).ConfigureAwait(false);

        if (selectedRasters.Length == 0)
        {
            return null;
        }

        var fetch = new PostGisTileFetch
        {
            RasterStore = rasterStore,
            Request = tileContext.Request,
            SelectedRasters = selectedRasters,
            TileSpec = tileContext.TileSpec
        };
        var tileResult = tileContext.TileSpec.Mode == RasterTileGridMode.WebMercatorQuad
            ? await FetchWebMercatorTileAsync(fetch, cancellationToken).ConfigureAwait(false)
            : await FetchWindowedTileAsync(fetch, cancellationToken).ConfigureAwait(false);

        return tileResult is { Data.Length: > 0 }
            ? RasterTileRenderResult.Success(tileResult.Value.Data, selectedRasters.Length)
            : null;
    }

    private static Task<RasterResult?> FetchWebMercatorTileAsync(
        PostGisTileFetch fetch,
        CancellationToken cancellationToken)
        => fetch.SelectedRasters.Length == 1
            ? fetch.RasterStore.GetImageTileAsync(
                fetch.Request.StorageLayerId,
                fetch.SelectedRasters[0].Id,
                fetch.Request.TileMatrix,
                fetch.Request.TileRow,
                fetch.Request.TileCol,
                RasterFormat.PNG,
                cancellationToken)
            : fetch.RasterStore.GetMosaicImageTileAsync(
                fetch.Request.StorageLayerId,
                fetch.SelectedRasters.Select(static r => r.Id).ToArray(),
                RasterMergeStrategy.Newest,
                fetch.Request.TileMatrix,
                fetch.Request.TileRow,
                fetch.Request.TileCol,
                RasterFormat.PNG,
                cancellationToken);

    private static Task<RasterResult?> FetchWindowedTileAsync(
        PostGisTileFetch fetch,
        CancellationToken cancellationToken)
    {
        var window = new RasterTileWindow
        {
            MinX = fetch.TileSpec.Bounds.XMin,
            MinY = fetch.TileSpec.Bounds.YMin,
            MaxX = fetch.TileSpec.Bounds.XMax,
            MaxY = fetch.TileSpec.Bounds.YMax,
            Srid = fetch.TileSpec.Srid,
            TileWidth = fetch.TileSpec.Width,
            TileHeight = fetch.TileSpec.Height
        };

        return fetch.SelectedRasters.Length == 1
            ? fetch.RasterStore.GetImageTileAsync(
                fetch.Request.StorageLayerId,
                fetch.SelectedRasters[0].Id,
                window,
                RasterFormat.PNG,
                cancellationToken)
            : fetch.RasterStore.GetMosaicImageTileAsync(
                fetch.Request.StorageLayerId,
                fetch.SelectedRasters.Select(static r => r.Id).ToArray(),
                RasterMergeStrategy.Newest,
                window,
                RasterFormat.PNG,
                cancellationToken);
    }

    private static async Task<RasterTileRenderResult?> TryRenderCogTileAsync(
        HttpContext context,
        (RasterTileRequest Request, string TileMatrixSetId) tile,
        CancellationToken cancellationToken)
    {
        var request = tile.Request;
        var cogResolver = context.RequestServices.GetService<ICogTileResolver>();
        if (cogResolver is null || ResolveCogStorageLayer(request) is not { } lookupLayerId)
        {
            return null;
        }

        var lookup = await cogResolver.GetTileForLayerAsync(
            new CogLayerTileRequest
            {
                LayerId = lookupLayerId,
                TileMatrixSetId = tile.TileMatrixSetId,
                Level = request.TileMatrix,
                Row = request.TileRow,
                Col = request.TileCol,
                Format = RasterFormat.PNG,
            },
            cancellationToken).ConfigureAwait(false);

        if (lookup.EditionGateHit)
        {
            return RasterTileRenderResult.Failure(StandardErrorHelpers.CreatePaymentRequired(
                context,
                "COG Serving requires an active Pro entitlement. Install a license that includes 'raster.cloud-cog-serving'.",
                ["entitlement: raster.cloud-cog-serving"]));
        }

        if (CogTileRefusalHttpResults.TryCreate(context, lookup) is { } refusal)
        {
            return RasterTileRenderResult.Failure(refusal);
        }

        return lookup.Result is { Data.Length: > 0 }
            ? RasterTileRenderResult.Success(lookup.Result.Value.Data, 1)
            : null;
    }

    private static int? ResolveCogStorageLayer(RasterTileRequest request)
    {
        if (request.Snapshot is not { } snapshot
            || !snapshot.Index.PublicationsById.TryGetValue(request.PublicationId, out var publication)
            || snapshot.ResolveStorageLayerId(publication) is not { } storageLayerId)
        {
            return null;
        }

        return CogPublicationBinding.Resolve(snapshot, storageLayerId)?.Metadata.Id == request.PublicationId
            ? storageLayerId
            : null;
    }

    private static RasterTileRenderResult CreateTransparentTile(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        var bytes = SkiaMapRenderer.EncodeSurface(surface, "png");
        return RasterTileRenderResult.Success(bytes, 0);
    }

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
        return xMax > xMin && yMax > yMin
            ? new CogMercatorExtent { XMin = xMin, YMin = yMin, XMax = xMax, YMax = yMax }
            : null;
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

    internal static int NeededCogZoom(double resolution, int tileWidth)
    {
        if (double.IsNaN(resolution) || tileWidth <= 0)
        {
            return 0;
        }

        if (resolution <= 0d)
        {
            return resolution == 0d ? TileMath.MaxSupportedZoomLevel : 0;
        }

        var zoom = Math.Ceiling(Math.Log2(CogWorldSpan / (tileWidth * resolution)) - 1e-9);
        return double.IsNaN(zoom) || zoom <= 0d
            ? 0
            : zoom >= TileMath.MaxSupportedZoomLevel
                ? TileMath.MaxSupportedZoomLevel
                : (int)zoom;
    }

    internal static List<CogTileAddress> CoverMercatorExtent(CogMercatorExtent extent, int zoom, int maxTiles)
    {
        var count = 1 << zoom;
        var span = CogWorldSpan / count;
        var origin = CogWorldSpan / 2;
        var minX = TileMath.ClampToTileIndex(Math.Floor(((extent.XMin + origin) / span) + CogEdgeTolerance), count);
        var maxX = TileMath.ClampToTileIndex(Math.Ceiling(((extent.XMax + origin) / span) - CogEdgeTolerance) - 1d, count);
        var minY = TileMath.ClampToTileIndex(Math.Floor(((origin - extent.YMax) / span) + CogEdgeTolerance), count);
        var maxY = TileMath.ClampToTileIndex(Math.Ceiling(((origin - extent.YMin) / span) - CogEdgeTolerance) - 1d, count);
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
