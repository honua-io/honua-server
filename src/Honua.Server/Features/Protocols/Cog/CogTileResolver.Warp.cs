// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogTileResolver
{
    private async ValueTask<CogStandaloneTileOutcome> HandleUnsupportedSourceAsync(
        PinnedServeRequest serve,
        CogSupportEvaluation support,
        CancellationToken cancellationToken)
    {
        if (CanFallbackToWarped(serve, support))
        {
            return await TryServeWarpedTileAsync(serve, cancellationToken).ConfigureAwait(false);
        }

        if (support.Disposition == CogSupportDisposition.UnsupportedCompression)
        {
            CogLog.UnsupportedCompression(_logger, serve.Pinned.Metadata.Compression, serve.Request.Registration.Id);
        }

        return new CogStandaloneTileOutcome { SupportFailure = support, ObjectETag = serve.Pinned.ETag };
    }

    private bool CanFallbackToWarped(PinnedServeRequest serve, CogSupportEvaluation support)
        => _warpedReader is not null
            && support.Disposition == CogSupportDisposition.UnsupportedCrs
            && serve.Request.RenderSpec is not { IsDefault: false }
            && serve.Request.OutputFormat == CogTileOutputFormat.Png
            && CogSupportMatrix.EvaluateForWarpedServe(serve.Pinned.Metadata, serve.Request.OutputFormat).IsSupported;

    private async ValueTask<CogStandaloneTileOutcome> TryServeWarpedTileAsync(
        PinnedServeRequest serve,
        CancellationToken cancellationToken)
    {
        if (_warpedReader is null
            || serve.Request.RenderSpec is { IsDefault: false }
            || serve.Request.OutputFormat != CogTileOutputFormat.Png
            || !CogSupportMatrix.EvaluateForWarpedServe(serve.Pinned.Metadata, serve.Request.OutputFormat).IsSupported)
        {
            return LogWarpedNotFound(serve);
        }

        var target = BuildWarpTarget(serve);
        var outcome = await ExecuteWarpedRequestAsync(serve, target, cancellationToken).ConfigureAwait(false);
        if (outcome.AdmissionDenial is not null)
        {
            return new CogStandaloneTileOutcome { AdmissionDenial = outcome.AdmissionDenial, ObjectETag = serve.Pinned.ETag };
        }

        if (outcome.BudgetExceededMessage is not null)
        {
            return new CogStandaloneTileOutcome { BudgetExceededMessage = outcome.BudgetExceededMessage, ObjectETag = serve.Pinned.ETag };
        }

        if (outcome.Block is null || CogWarpedTileReader.EncodeBlockPng(outcome.Block, serve.Pinned.Metadata) is not { } png)
        {
            return LogWarpedNotFound(serve);
        }

        var tile = new RasterResult { Data = png, ContentType = "image/png", Width = outcome.Block.Width, Height = outcome.Block.Height, Srid = 3857 };
        return new CogStandaloneTileOutcome { Tile = tile, ObjectETag = serve.Pinned.ETag };
    }

    private static (CogRegistration Registration, RasterWindowRequest WarpRequest) BuildWarpTarget(PinnedServeRequest serve)
    {
        var registration = serve.Request.Registration with
        {
            Metadata = serve.Pinned.Metadata,
            ObjectETag = serve.Pinned.ETag,
        };
        var warpRequest = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget
            {
                TileMatrixSetId = "WebMercatorQuad",
                TileMatrix = serve.Request.Tile.Z,
                TileRow = serve.Request.Tile.Y,
                TileCol = serve.Request.Tile.X,
            },
            TileSize = serve.Pinned.Metadata.TileWidth == 512 ? 512 : 256,
            Resampling = Honua.Core.Features.Rasters.Warp.RasterResampling.Bilinear,
        };
        return (registration, warpRequest);
    }

    private CogStandaloneTileOutcome LogWarpedNotFound(PinnedServeRequest serve)
    {
        CogLog.CogTileNotFound(_logger, serve.Request.Registration.Id, serve.Request.Tile.Z, serve.Request.Tile.Y, serve.Request.Tile.X);
        return new CogStandaloneTileOutcome { ObjectETag = serve.Pinned.ETag };
    }

    private async ValueTask<WarpedTileReadResult> ExecuteWarpedRequestAsync(
        PinnedServeRequest serve,
        (CogRegistration Registration, RasterWindowRequest WarpRequest) target,
        CancellationToken cancellationToken)
    {
        if (_warpedReader is CogWarpedTileReader concrete)
        {
            return await concrete.ReadAdmittedTileAsync(
                new WarpedTileReadRequest
                {
                    Registration = target.Registration,
                    Request = target.WarpRequest,
                    AdmitAsync = (estimate, ct) => AdmitEstimateAsync(serve.Request, estimate, ct),
                },
                cancellationToken).ConfigureAwait(false);
        }

        var fallbackEstimate = RasterWorkEstimators.ForWarpedCogTile(new WarpedCogWorkInput
        {
            Metadata = serve.Pinned.Metadata,
            CompressedRangeBytes = _admissionPolicy?.CurrentOptions.MaxObjectRangeBytes ?? MaxCompressedTileBytes,
            TileCount = RasterWarpPlanner.DefaultMaxSourceTiles,
            RangeCount = RasterWarpPlanner.DefaultMaxSourceTiles,
            OutputWidth = target.WarpRequest.TileSize,
            OutputHeight = target.WarpRequest.TileSize,
        });
        using var admission = await AdmitEstimateAsync(serve.Request, fallbackEstimate, cancellationToken).ConfigureAwait(false);
        if (admission is not null && !admission.IsAdmitted)
        {
            return new WarpedTileReadResult { AdmissionDenial = admission };
        }

        var block = await _warpedReader!.ReadTileAsync(target.Registration, target.WarpRequest, cancellationToken).ConfigureAwait(false);
        return new WarpedTileReadResult { Block = block };
    }
}
