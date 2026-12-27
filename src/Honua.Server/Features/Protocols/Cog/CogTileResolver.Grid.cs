// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed record CogStandaloneTileRequest
{
    public required CogRegistration Registration { get; init; }

    public string TileMatrixSetId { get; init; } = TileMatrixSetRegistry.WebMercatorQuadId;

    public required TileIndex Tile { get; init; }

    public required CogTileOutputFormat OutputFormat { get; init; }

    public string? TenantId { get; init; }

    public bool AsyncRequested { get; init; }

    public RasterRenderSpec? RenderSpec { get; init; }
}

internal sealed record CogStandaloneTileOutcome
{
    public RasterResult? Tile { get; init; }

    public string? ObjectETag { get; init; }

    public CogSupportEvaluation? SupportFailure { get; init; }

    public RasterAdmissionDecision? AdmissionDenial { get; init; }

    public CogTileFailure? Failure { get; init; }

    public RasterRenderError? RenderError { get; init; }

    public bool ReadFailed { get; init; }
}

internal sealed record CogTileResolverDependencies
{
    public required IEnumerable<ICloudRangeReader> RangeReaders { get; init; }

    public required ICogMetadataReader MetadataReader { get; init; }

    public required ICogStore CogStore { get; init; }

    public required IMemoryCache Cache { get; init; }

    public required ILogger<CogTileResolver> Logger { get; init; }

    public ILicenseEntitlementService? LicenseEntitlementService { get; init; }

    public IRasterAdmissionPolicy? AdmissionPolicy { get; init; }

    public NativeGeoprocessingWorkers? NativeWorkers { get; init; }

    public ICogWarpedReader? WarpedReader { get; init; }

    public ITileMatrixSetRegistry? TileMatrixSets { get; init; }

    public ICogFootprintTransformer? Footprints { get; init; }

    public ITenantContext? TenantContext { get; init; }

    public ISchemaContext? SchemaContext { get; init; }
}

internal sealed partial class CogTileResolver
{
    private (long Offset, int Length)? TryGetValidatedTileRange(TileReadSpec spec)
    {
        var offset = spec.Source.Overview.TileOffsets[spec.Source.TileIndex];
        var length = spec.Source.Overview.TileByteCounts[spec.Source.TileIndex];
        return IsTileByteRangeInObject(spec, offset, length) ? (offset, length) : null;
    }

    // Only a Web Mercator extent can be compared with the tile here; the warped reader decides for the rest.
    private static bool CannotIntersectTile(CogMetadata metadata, TileRequest request)
    {
        if (metadata.Srid != 3857 || !request.IsWebMercatorQuad)
        {
            return false;
        }

        var tileBounds = TileMath.GetTileBounds(request.Tile.X, request.Tile.Y, request.Tile.Z);
        var extent = metadata.Extent;
        if (extent.XMax <= extent.XMin || extent.YMax <= extent.YMin)
        {
            return false;
        }

        return !Overlaps(extent, ToExtent(tileBounds, 3857));
    }

    private static bool Overlaps(RasterExtent first, RasterExtent second)
        => first.XMin < second.XMax && second.XMin < first.XMax && first.YMin < second.YMax && second.YMin < first.YMax;

    private static CogOverviewLevel? FindBestOverviewLevel(CogMetadata metadata, int requestedLevel)
    {
        if (metadata.OverviewLevels.Length == 0)
        {
            return null;
        }

        var extentWidth = metadata.Extent.XMax - metadata.Extent.XMin;
        var extentHeight = metadata.Extent.YMax - metadata.Extent.YMin;
        if (extentWidth <= 0 || extentHeight <= 0 || metadata.TileWidth <= 0 || metadata.TileHeight <= 0)
        {
            return metadata.OverviewLevels[0];
        }

        var requestedBounds = TileMath.GetTileBounds(0, 0, requestedLevel);
        var tileSpanX = requestedBounds.XMax - requestedBounds.XMin;
        var tileSpanY = requestedBounds.YMax - requestedBounds.YMin;
        if (tileSpanX <= 0 || tileSpanY <= 0)
        {
            return metadata.OverviewLevels[0];
        }

        var candidateResolutions = new (double ResolutionX, double ResolutionY)[metadata.OverviewLevels.Length];
        for (var i = 0; i < metadata.OverviewLevels.Length; i++)
        {
            var overview = metadata.OverviewLevels[i];
            candidateResolutions[i] = overview.Width > 0 && overview.Height > 0
                ? (extentWidth / overview.Width, extentHeight / overview.Height)
                : (0d, 0d);
        }

        var bestIndex = OverviewLevelSelector.SelectBestIndex(
            tileSpanX, tileSpanY, metadata.TileWidth, metadata.TileHeight, candidateResolutions);

        return bestIndex >= 0 ? metadata.OverviewLevels[bestIndex] : metadata.OverviewLevels[0];
    }

    private static CogTileSource? ResolveTileSource(CogMetadata metadata, TileIndex tile)
    {
        var overview = FindBestOverviewLevel(metadata, tile.Z);
        if (overview is not null && ResolveStoredTile(metadata, overview, tile) is { } storedIndex)
        {
            return new CogTileSource(overview, storedIndex, null);
        }

        if (metadata.Compression == "JPEG" || metadata.OverviewLevels.Length == 0)
        {
            return null;
        }

        var fullResolution = metadata.OverviewLevels.MaxBy(candidate => candidate.Width)!;
        for (var shift = 1; shift <= tile.Z && CogTileOverzoom.CanUpsample(metadata, shift); shift++)
        {
            var ancestor = new TileIndex(tile.Z - shift, tile.X >> shift, tile.Y >> shift);
            if (ResolveStoredTile(metadata, fullResolution, ancestor) is { } ancestorIndex)
            {
                var quadrantMask = (1 << shift) - 1;
                var quadrant = new CogOverzoomQuadrant(shift, tile.X & quadrantMask, tile.Y & quadrantMask);
                return new CogTileSource(fullResolution, ancestorIndex, quadrant);
            }
        }

        return null;
    }

    private static int? ResolveStoredTile(CogMetadata metadata, CogOverviewLevel overview, TileIndex tile)
        => TryResolveAlignedTileIndex(metadata, overview, tile) is { } tileIndex
            && tileIndex >= 0
            && tileIndex < overview.TileOffsets.Length
            && tileIndex < overview.TileByteCounts.Length
                ? tileIndex
                : null;

    private static int? TryResolveAlignedTileIndex(
        CogMetadata metadata,
        CogOverviewLevel overviewLevel,
        TileIndex tile)
    {
        if (metadata.Srid != 3857)
        {
            return null;
        }

        var bounds = TryComputeAlignedPixelWindow(metadata, overviewLevel, tile);
        if (bounds is not { } window)
        {
            return null;
        }

        var tileX = window.MinX / metadata.TileWidth;
        var tileY = window.MinY / metadata.TileHeight;
        var tilesAcross = (overviewLevel.Width + metadata.TileWidth - 1) / metadata.TileWidth;
        var tilesDown = (overviewLevel.Height + metadata.TileHeight - 1) / metadata.TileHeight;
        return tileX >= 0 && tileX < tilesAcross && tileY >= 0 && tileY < tilesDown
            ? (tileY * tilesAcross) + tileX
            : null;
    }

    private static (int MinX, int MinY)? TryComputeAlignedPixelWindow(
        CogMetadata metadata,
        CogOverviewLevel overviewLevel,
        TileIndex tile)
    {
        var extentWidth = metadata.Extent.XMax - metadata.Extent.XMin;
        var extentHeight = metadata.Extent.YMax - metadata.Extent.YMin;
        if (extentWidth <= 0 || extentHeight <= 0 || overviewLevel.Width <= 0 || overviewLevel.Height <= 0)
        {
            return null;
        }

        var tileBounds = TileMath.GetTileBounds(tile.X, tile.Y, tile.Z);
        var pixelWidth = extentWidth / overviewLevel.Width;
        var pixelHeight = extentHeight / overviewLevel.Height;
        if (ResolvePixelCoordinate((tileBounds.XMin - metadata.Extent.XMin) / pixelWidth) is not { } minX
            || ResolvePixelCoordinate((tileBounds.XMax - metadata.Extent.XMin) / pixelWidth) is not { } maxX
            || ResolvePixelCoordinate((metadata.Extent.YMax - tileBounds.YMax) / pixelHeight) is not { } minY
            || ResolvePixelCoordinate((metadata.Extent.YMax - tileBounds.YMin) / pixelHeight) is not { } maxY)
        {
            return null;
        }

        var aligned = maxX - minX == metadata.TileWidth
            && maxY - minY == metadata.TileHeight
            && minX >= 0 && minY >= 0
            && maxX <= overviewLevel.Width && maxY <= overviewLevel.Height
            && minX % metadata.TileWidth == 0 && minY % metadata.TileHeight == 0;
        return aligned ? (minX, minY) : null;
    }

    private static int? ResolvePixelCoordinate(double value)
    {
        if (!double.IsFinite(value))
        {
            return null;
        }

        var rounded = Math.Round(value);
        if (Math.Abs(value - rounded) > 1e-3 || rounded < int.MinValue || rounded > int.MaxValue)
        {
            return null;
        }

        return (int)rounded;
    }

    private bool IsTileByteRangeInObject(TileReadSpec spec, long offset, int length)
    {
        if (offset <= 0 || length <= 0)
        {
            return false;
        }

        if (offset > spec.Pinned.ObjectSizeBytes || length > spec.Pinned.ObjectSizeBytes - offset)
        {
            CogLog.CogTileNotFound(_logger, spec.Request.Registration.Id, spec.Request.Tile.Z, spec.Request.Tile.Y, spec.Request.Tile.X);
            return false;
        }

        return true;
    }

    private async ValueTask<RasterAdmissionDecision?> AdmitTileWorkAsync(
        TileReadSpec spec,
        long tileByteLength,
        CancellationToken cancellationToken)
    {
        var metadata = spec.Pinned.Metadata;
        var estimate = spec.Request.RenderSpec is { IsDefault: false } render
            ? RasterWorkEstimators.ForRenderedCogTile(metadata, tileByteLength, CountDrawnBands(render, metadata))
            : RasterWorkEstimators.ForCogTile(metadata, tileByteLength);
        return await AdmitEstimateAsync(spec.Request, estimate, cancellationToken).ConfigureAwait(false);
    }

    private static int CountDrawnBands(RasterRenderSpec spec, CogMetadata metadata)
        => (RasterRenderRules.ReferencedBands(spec)?.Count ?? metadata.BandCount) + (spec.Expression?.Outputs.Count ?? 0);

    private async ValueTask<RasterAdmissionDecision?> AdmitEstimateAsync(
        TileRequest request,
        RasterWorkEstimate estimate,
        CancellationToken cancellationToken)
    {
        if (_admissionPolicy is null)
        {
            return null;
        }

        var promotionProcessId = _nativeWorkers is null
            ? null
            : await _nativeWorkers.PromotionProcessIdAsync(CogSupportMatrix.DefaultPromotionProcessId, cancellationToken)
                .ConfigureAwait(false);
        return _admissionPolicy.Admit(estimate with
        {
            TenantId = request.TenantId,
            AsyncRequested = request.AsyncRequested,
            PromotionProcessId = promotionProcessId
        });
    }

    private static RasterFormat ToFallbackRasterFormat(CogTileOutputFormat outputFormat) => outputFormat switch
    {
        CogTileOutputFormat.Jpeg => RasterFormat.JPEG,
        CogTileOutputFormat.Tiff => RasterFormat.TIFF,
        CogTileOutputFormat.Cog => RasterFormat.COG,
        CogTileOutputFormat.Raw => RasterFormat.Raw,
        _ => RasterFormat.PNG
    };

    private sealed record CachedCogMetadata(CogMetadata Metadata, string ETag, long ObjectSizeBytes);

    private sealed class TileRequest
    {
        public required CogRegistration Registration { get; init; }

        public string TileMatrixSetId { get; init; } = TileMatrixSetRegistry.WebMercatorQuadId;

        public bool IsWebMercatorQuad => string.Equals(TileMatrixSetId, TileMatrixSetRegistry.WebMercatorQuadId, StringComparison.OrdinalIgnoreCase);

        public required TileIndex Tile { get; init; }

        public required RasterFormat Format { get; init; }

        public required CogTileOutputFormat OutputFormat { get; init; }

        public string? TenantId { get; init; }

        public bool AsyncRequested { get; init; }

        public RasterRenderSpec? RenderSpec { get; init; }

        public bool HasRenderParameters => RenderSpec is { IsDefault: false };

        // Set for callers that draw the tile into a larger image instead of handing it out.
        public bool IsForComposition { get; init; }
    }

    private sealed record MetadataLoadRequest(string CacheKey, CogRegistration Registration);

    private sealed record PinnedServeRequest(TileRequest Request, CachedCogMetadata Pinned, string MetadataSource);

    private sealed record TileReadSpec(TileRequest Request, CachedCogMetadata Pinned, CogTileSource Source);

    private sealed record CogTileSource(CogOverviewLevel Overview, int TileIndex, CogOverzoomQuadrant? Quadrant);
}
