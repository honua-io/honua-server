// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using SpecResampling = Honua.Core.Features.Raster.Rendering.RasterResampling;
using WarpResampling = Honua.Core.Features.Rasters.Warp.RasterResampling;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogTileResolver
{
    internal const string UnsupportedTileSizeMessage =
        "COG imagery is served only in tile matrix sets whose tiles are 256 x 256 or 512 x 512 pixels.";

    private bool MustReproject(PinnedServeRequest serve)
        => _warpedReader is not null
            && (!serve.Request.IsWebMercatorQuad || !CogSupportMatrix.IsOnWebMercatorGrid(serve.Pinned.Metadata));

    private async ValueTask<CogStandaloneTileOutcome> TryServeWarpedTileAsync(
        PinnedServeRequest serve,
        CancellationToken cancellationToken)
    {
        // Raw samples are the stored tiles themselves, so a tile that has to be computed has none.
        if (_warpedReader is null
            || serve.Request.OutputFormat == CogTileOutputFormat.Raw
            || CannotIntersectTile(serve.Pinned.Metadata, serve.Request))
        {
            return LogTileNotFound(serve);
        }

        if (FindRenderError(serve) is { } renderError)
        {
            return new CogStandaloneTileOutcome { RenderError = renderError, ObjectETag = serve.Pinned.ETag };
        }

        // A map is composed from several tiles, so the ground outside the file has to stay transparent.
        var outputFormat = serve.Request is { IsForComposition: true, OutputFormat: CogTileOutputFormat.Jpeg }
            ? CogTileOutputFormat.Png
            : serve.Request.OutputFormat;
        var support = serve.Request.HasRenderParameters
            ? CogSupportMatrix.EvaluateForWarpedRender(serve.Pinned.Metadata)
            : CogSupportMatrix.EvaluateForWarpedServe(serve.Pinned.Metadata, outputFormat);
        if (!support.IsSupported)
        {
            // The extent of a source without usable georeferencing is not a place on the map.
            return support.Disposition != CogSupportDisposition.InvalidSource
                && await IsOutsideFootprintAsync(serve, cancellationToken).ConfigureAwait(false)
                ? LogTileNotFound(serve)
                : DescribeWarpedRefusal(serve, support);
        }

        return ResolveOutputTile(serve) is { } output
            ? await ReadWarpedTileAsync(serve, (output.TileSize, output.Extent, outputFormat), cancellationToken).ConfigureAwait(false)
            : LogTileNotFound(serve);
    }

    private async ValueTask<bool> IsOutsideFootprintAsync(PinnedServeRequest serve, CancellationToken cancellationToken)
    {
        var metadata = serve.Pinned.Metadata;
        if (_footprints is null || ResolveOutputTile(serve) is not { Extent: { Srid: { } outputSrid } tile })
        {
            return false;
        }

        var footprint = await _footprints
            .TransformFootprintAsync(metadata.Extent with { Srid = metadata.Srid }, outputSrid, cancellationToken)
            .ConfigureAwait(false);
        return footprint is { } covered && !Overlaps(covered, tile);
    }

    private async ValueTask<CogStandaloneTileOutcome> ReadWarpedTileAsync(
        PinnedServeRequest serve,
        (int TileSize, RasterExtent Extent, CogTileOutputFormat Format) output,
        CancellationToken cancellationToken)
    {
        if (output.TileSize is not (256 or 512))
        {
            return new CogStandaloneTileOutcome
            {
                Failure = new CogTileFailure(CogTileFailureReason.UnsupportedTileSize, UnsupportedTileSizeMessage),
                ObjectETag = serve.Pinned.ETag,
            };
        }

        var result = await _warpedReader!.ReadTileAsync(BuildWarpedRead(serve, output.TileSize), cancellationToken).ConfigureAwait(false);
        if (result.AdmissionDenial is not null || result.Failure is not null)
        {
            return new CogStandaloneTileOutcome { AdmissionDenial = result.AdmissionDenial, Failure = result.Failure, ObjectETag = serve.Pinned.ETag };
        }

        if (result.Block is { } emptyBlock && !HasAnyValidPixel(emptyBlock))
        {
            // A warped tile holding only masked, NoData, or non-finite pixels has no imagery
            // here; leave it absent so an overlapping file underneath can draw instead.
            return LogTileNotFound(serve);
        }

        return result.Block is { } block
            && EncodeWarpedBlock(serve, block, (output.Format, output.Extent, cancellationToken)) is { } encoded
            ? new CogStandaloneTileOutcome
            {
                Tile = new RasterResult { Data = encoded.Data, ContentType = encoded.ContentType, Width = block.Width, Height = block.Height, Srid = output.Extent.Srid },
                ObjectETag = serve.Pinned.ETag,
            }
            : LogTileNotFound(serve) with { ReadFailed = result.ReadFailed || result.Block is not null };
    }

    private static bool HasAnyValidPixel(RasterBlock block)
    {
        var hasNoData = block.NoData.HasValue && double.IsFinite(block.NoData.Value);
        var noData = block.NoData.GetValueOrDefault();
        for (var i = 0; i < block.Mask.Length; i++)
        {
            if (block.Mask[i] == 0)
            {
                continue;
            }

            for (var band = 0; band < block.Bands.Count; band++)
            {
                var value = block.Bands[band][i];
                if (double.IsFinite(value) && (!hasNoData || !CogNoData.Matches(value, noData)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (byte[] Data, string ContentType)? EncodeWarpedBlock(
        PinnedServeRequest serve,
        RasterBlock block,
        (CogTileOutputFormat Format, RasterExtent Extent, CancellationToken CancellationToken) output)
        => serve.Request.RenderSpec is { IsDefault: false } spec
            ? CogRenderedTileEncoder.Encode(
                new CogRenderedTileRequest(
                    CogRenderedTileEncoder.AtStoredPrecision(block),
                    serve.Pinned.Metadata,
                    (spec, output.Format)),
                output.CancellationToken)
            : CogWarpedTileEncoder.Encode(block, serve.Pinned.Metadata, (output.Format, output.Extent));

    private static RasterRenderError? FindRenderError(PinnedServeRequest serve)
    {
        if (serve.Request.RenderSpec is not { IsDefault: false } spec)
        {
            return null;
        }

        var metadata = serve.Pinned.Metadata;
        return serve.Request.OutputFormat is CogTileOutputFormat.Png or CogTileOutputFormat.Jpeg or CogTileOutputFormat.WebP
            ? RasterRenderRules.Validate(spec, new RasterSourceBands(metadata.BandCount, CogSampleReader.SampleType(metadata)))
                ?? CogRenderedTileEncoder.FindColourModelError(spec, metadata)
            : new RasterRenderError(
                RasterRenderErrorCodes.UnsupportedParameter,
                "Render parameters draw an image; request png, jpg or webp, or drop them to receive the sample values.");
    }

    // A stored tile is drawn as it is, so blending between pixels and the file's mask need the warped reader.
    private bool NeedsWarpedRender(PinnedServeRequest serve, CogTileSource source)
        => _warpedReader is not null
            && serve.Request.RenderSpec is { IsDefault: false } spec
            && (source.Overview.Mask is not null
                || (source.Quadrant is not null && spec.Resampling == SpecResampling.Bilinear));

    private static CogStandaloneTileOutcome DescribeWarpedRefusal(PinnedServeRequest serve, CogSupportEvaluation support)
    {
        var outcome = new CogStandaloneTileOutcome { SupportFailure = support, ObjectETag = serve.Pinned.ETag };
        return DescribeRefusal(outcome) is { } failure ? outcome with { SupportFailure = null, Failure = failure } : outcome;
    }

    private static CogTileFailure? DescribeRefusal(CogStandaloneTileOutcome outcome)
    {
        CogTileFailureReason? reason = outcome.SupportFailure?.Disposition switch
        {
            CogSupportDisposition.UnsupportedCompression or CogSupportDisposition.UnsupportedPredictor => CogTileFailureReason.UnsupportedCodec,
            CogSupportDisposition.UnsupportedSampleLayout or CogSupportDisposition.UnsupportedOutputFormat => CogTileFailureReason.UnsupportedSampleType,
            _ => null,
        };
        return outcome.Failure ?? (reason is { } known ? new CogTileFailure(known, outcome.SupportFailure!.Reason) : null);
    }

    // TileSize is zero for tiles that are not square.
    // A Web Mercator source stored in 512-pixel tiles keeps that size when only some of its tiles are aligned.
    private (int TileSize, RasterExtent Extent)? ResolveOutputTile(PinnedServeRequest serve)
    {
        var (request, metadata) = (serve.Request, serve.Pinned.Metadata);
        if (request.IsWebMercatorQuad)
        {
            var tileSize = metadata is { Srid: 3857, TileWidth: 512 } ? 512 : 256;
            return (tileSize, ToExtent(TileMath.GetTileBounds(request.Tile.X, request.Tile.Y, request.Tile.Z), 3857));
        }

        return _tileMatrixSets is not null
            && _tileMatrixSets.TryGetGeometry(request.TileMatrixSetId, request.Tile.Z, out var geometry)
            && geometry.GetTileBounds(request.Tile.X, request.Tile.Y, request.Tile.Z) is { } bounds
            ? (geometry.TileWidth == geometry.TileHeight ? geometry.TileWidth : 0, ToExtent(bounds, geometry.Srid))
            : null;
    }

    private static RasterExtent ToExtent(TileBounds bounds, int srid)
        => new() { XMin = bounds.XMin, YMin = bounds.YMin, XMax = bounds.XMax, YMax = bounds.YMax, Srid = srid };

    private WarpedTileReadRequest BuildWarpedRead(PinnedServeRequest serve, int tileSize) => new()
    {
        Registration = serve.Request.Registration with
        {
            Metadata = serve.Pinned.Metadata,
            ObjectETag = serve.Pinned.ETag,
            ObjectSizeBytes = serve.Pinned.ObjectSizeBytes,
        },
        Window = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget
            {
                TileMatrixSetId = serve.Request.TileMatrixSetId,
                TileMatrix = serve.Request.Tile.Z,
                TileRow = serve.Request.Tile.Y,
                TileCol = serve.Request.Tile.X,
            },
            TileSize = tileSize,
            BandIndexes = serve.Request.RenderSpec is { } spec ? CogRenderedTileEncoder.SelectBands(spec).BandNumbers : null,
            NoDataOverride = serve.Request.RenderSpec?.NoData,
            RequireEveryBand = serve.Request.RenderSpec?.Expression is not null,
            Resampling = ResolveResampling(serve.Request.RenderSpec),
        },
        AdmitAsync = (estimate, token) => AdmitEstimateAsync(serve.Request, estimate, token),
    };

    private static WarpResampling ResolveResampling(RasterRenderSpec? spec)
        => spec is { IsDefault: false, Resampling: SpecResampling.Nearest } ? WarpResampling.Nearest : WarpResampling.Bilinear;

    private CogStandaloneTileOutcome LogTileNotFound(PinnedServeRequest serve)
    {
        CogLog.CogTileNotFound(_logger, serve.Request.Registration.Id, serve.Request.Tile.Z, serve.Request.Tile.Y, serve.Request.Tile.X);
        return new CogStandaloneTileOutcome { ObjectETag = serve.Pinned.ETag };
    }
}
