// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Protocols.Zarr.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Features.Protocols.Zarr;

internal sealed partial class ZarrTileService
{
    internal static RasterRenderSpecBindResult BindRenderParameters(IQueryCollection query)
        => query.ContainsKey("format")
            ? RasterRenderSpecBindResult.Fail(
                RasterRenderErrorCodes.UnsupportedParameter,
                "Parameter 'format' is not supported on this endpoint; datacube tiles are served as PNG.",
                ["format"])
            : RasterRenderHttp.BindQuery(query);

    private static RasterRenderError? ValidateSliceRenderSpec(RasterRenderSpec spec, string dataType)
    {
        if (spec.IsDefault)
        {
            return null;
        }

        if (ZarrTileBlockBuilder.ResolveSampleType(dataType) is not { } sampleType)
        {
            return new RasterRenderError(
                RasterRenderErrorCodes.InvalidParameter,
                $"Zarr dtype '{dataType}' is not supported for render parameters.");
        }

        return RasterRenderRules.Validate(spec, new RasterSourceBands(1, sampleType));
    }

    private static byte[] RenderTileBytes(ZarrSubsetResult result, ZarrTileSlicePlan slice, RasterRenderSpec spec)
        => spec.IsDefault
            ? ZarrTileRenderer.RenderWithTypedFill(
                result,
                slice,
                ZarrTileRenderer.DefaultTileSize,
                colormap: null,
                fillValue: slice.Plan.Array.ServedFillValue)
            : ZarrTileBlockBuilder.RenderPng(new ZarrTileRenderInput
            {
                Result = result,
                Slice = slice,
                Spec = spec,
                TileSize = ZarrTileRenderer.DefaultTileSize,
                FillValue = slice.Plan.Array.ServedFillValue,
            });

    private IResult FinalizeTileResponse(HttpContext context, ZarrTileResponseMeta meta, ZarrSubsetResult result)
    {
        var png = RenderTileBytes(result, meta.Slice, meta.RenderSpec);
        ApplyTileResponseHeaders(context, meta);
        ZarrLog.DatacubeTileRendered(_logger, meta.LayerId, result.Variable, meta.Z, meta.X, meta.Y, png.Length);
        return Results.Bytes(png, "image/png");
    }

    private static void ApplyTileResponseHeaders(HttpContext context, ZarrTileResponseMeta meta)
    {
        context.Response.Headers[ZarrTilePlanConstants.StoreIdHeader] = ZarrTilePlanBuilder.FormatStoreId(meta.Registration.Id);
        if (!meta.RenderSpec.IsDefault)
        {
            context.Response.Headers.CacheControl = "no-store";
        }

        var cacheKey = new ZarrTileCacheKeyRequest
        {
            TenantAuthKey = ZarrTileCacheKey.ResolveTenantAuthKey(context),
            StoreId = meta.Registration.Id,
            RootVersion = meta.Registration.RootVersion,
            LayerId = meta.LayerId,
            TileMatrixSetId = meta.TileMatrixSetId,
            Z = meta.Z,
            X = meta.X,
            Y = meta.Y,
            Variable = meta.Variable,
            Datetime = meta.Datetime,
            VerticalIndex = meta.VerticalIndex,
            RenderSpecHash = meta.RenderSpec.CanonicalHash,
        };
        context.Response.Headers.ETag = ZarrTileCacheKey.BuildETag(cacheKey);
    }

    private sealed record ZarrTileResponseMeta
    {
        public required ZarrRegistration Registration { get; init; }
        public required ZarrTileSlicePlan Slice { get; init; }
        public required int LayerId { get; init; }
        public required string TileMatrixSetId { get; init; }
        public required int Z { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public required string Variable { get; init; }
        public string? Datetime { get; init; }
        public int? VerticalIndex { get; init; }
        public required RasterRenderSpec RenderSpec { get; init; }
    }
}
