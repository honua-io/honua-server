// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Honua.Server.Features.Protocols.Cog;

internal static class CogTileDecoder
{
    private const int DefaultLossyEncodeQuality = 85;

    public static RasterResult? DecodeAndFormat(CogTileDecodeContext context, byte[] tileData, ILogger logger)
    {
        var outputFormat = context.OutputFormat ?? MapOutputFormat(context.Format);
        var assembled = AssembleJpegIfNeeded(context, tileData, logger);
        if (assembled is null)
        {
            return null;
        }

        var metadata = context.Metadata;
        var predictor = context.Overview.Predictor > 0 ? context.Overview.Predictor : metadata.Predictor;
        var layout = new TilePixelLayout(metadata.TileWidth, metadata.BandCount, metadata.BitsPerSample, predictor, metadata.IsLittleEndian);
        var (decompressedData, contentType) = TileDecompressor.Decompress(assembled, metadata.Compression, layout);
        if (context.Quadrant is { } quadrant)
        {
            decompressedData = CogTileOverzoom.Upsample(decompressedData, metadata, quadrant);
        }

        if (context.RenderSpec is { IsDefault: false } renderSpec)
        {
            var rendered = CogTileRenderProcessor.Apply(metadata, decompressedData, renderSpec);
            if (rendered is null)
            {
                return null;
            }

            decompressedData = rendered.Samples;
            metadata = rendered.Metadata;
        }

        (decompressedData, contentType) = EncodeRequestedFormat((decompressedData, contentType), outputFormat, context with { Metadata = metadata });
        if (!CanServeRequestedFormat(outputFormat, contentType))
        {
            var requestedFormat = FormatName(outputFormat);
            CogLog.UnsupportedTileFormat(logger, context.RegistrationId, requestedFormat, contentType);
            return null;
        }

        CogLog.CogTileServed(logger, context.RegistrationId, context.Tile.Z, context.Tile.Y, context.Tile.X, decompressedData.Length, context.MetadataSource);
        return new RasterResult
        {
            Data = decompressedData,
            ContentType = contentType,
            Width = metadata.TileWidth,
            Height = metadata.TileHeight,
            Srid = metadata.Srid,
        };
    }

    internal static CogTileOutputFormat MapOutputFormat(RasterFormat format) => format switch
    {
        RasterFormat.PNG => CogTileOutputFormat.Png,
        RasterFormat.JPEG => CogTileOutputFormat.Jpeg,
        RasterFormat.TIFF => CogTileOutputFormat.Tiff,
        RasterFormat.COG => CogTileOutputFormat.Cog,
        RasterFormat.Raw => CogTileOutputFormat.Raw,
        _ => CogTileOutputFormat.Png
    };

    private static byte[]? AssembleJpegIfNeeded(CogTileDecodeContext context, byte[] tileData, ILogger logger)
    {
        if (context.Metadata.Compression != "JPEG")
        {
            return tileData;
        }

        var jpeg = JpegTileAssembler.Assemble(tileData, context.Overview.JpegTables, context.Metadata);
        if (jpeg is null)
        {
            CogLog.UndecodableJpegTile(logger, context.RegistrationId, context.Tile.Z, context.Tile.Y, context.Tile.X);
        }

        return jpeg;
    }

    private static (byte[] Data, string ContentType) EncodeRequestedFormat(
        (byte[] Data, string ContentType) tile,
        CogTileOutputFormat outputFormat,
        CogTileDecodeContext context)
    {
        var (data, contentType) = tile;
        if (contentType != "application/octet-stream")
        {
            return (data, contentType);
        }

        if (outputFormat == CogTileOutputFormat.Png)
        {
            var png = CogTileEncoder.EncodePng(data, context.Metadata);
            return png is not null ? (png, "image/png") : (data, contentType);
        }

        if (outputFormat is CogTileOutputFormat.Jpeg or CogTileOutputFormat.WebP)
        {
            var encoded = EncodeDisplayImageWithSkia(data, context.Metadata, outputFormat);
            var targetMime = outputFormat == CogTileOutputFormat.WebP ? "image/webp" : "image/jpeg";
            return encoded is not null ? (encoded, targetMime) : (data, contentType);
        }

        if (outputFormat is CogTileOutputFormat.Tiff or CogTileOutputFormat.Cog)
        {
            var bounds = TileMath.GetTileBounds(context.Tile.X, context.Tile.Y, context.Tile.Z);
            var tiff = CogTiffTileEncoder.Encode(data, context.Metadata, new RasterExtent
            {
                XMin = bounds.XMin,
                YMin = bounds.YMin,
                XMax = bounds.XMax,
                YMax = bounds.YMax,
                Srid = 3857,
            });
            return tiff is not null ? (tiff, "image/tiff") : (data, contentType);
        }

        return (data, contentType);
    }

    private static byte[]? EncodeDisplayImageWithSkia(
        byte[] samples,
        CogMetadata metadata,
        CogTileOutputFormat outputFormat)
    {
        var rgba = CogTileEncoder.DecodeToRgba8888(samples, metadata);
        if (rgba is null)
        {
            return null;
        }

        var info = new SKImageInfo(metadata.TileWidth, metadata.TileHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        var skFormat = outputFormat == CogTileOutputFormat.WebP
            ? SKEncodedImageFormat.Webp
            : SKEncodedImageFormat.Jpeg;
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(skFormat, DefaultLossyEncodeQuality);
        return encoded?.ToArray();
    }

    private static bool CanServeRequestedFormat(CogTileOutputFormat requestedFormat, string contentType) => requestedFormat switch
    {
        CogTileOutputFormat.Png => contentType == "image/png",
        CogTileOutputFormat.Jpeg => contentType == "image/jpeg",
        CogTileOutputFormat.WebP => contentType == "image/webp",
        CogTileOutputFormat.Tiff or CogTileOutputFormat.Cog => contentType == "image/tiff",
        CogTileOutputFormat.Raw => contentType == "application/octet-stream",
        _ => false,
    };

    private static string FormatName(CogTileOutputFormat format) => format switch
    {
        CogTileOutputFormat.Png => "PNG",
        CogTileOutputFormat.Jpeg => "JPEG",
        CogTileOutputFormat.WebP => "WEBP",
        CogTileOutputFormat.Tiff => "TIFF",
        CogTileOutputFormat.Raw => "Raw",
        CogTileOutputFormat.Cog => "COG",
        _ => "Unknown",
    };
}

internal sealed record CogTileDecodeContext
{
    public required long RegistrationId { get; init; }

    public required TileIndex Tile { get; init; }

    public required RasterFormat Format { get; init; }

    public CogTileOutputFormat? OutputFormat { get; init; }

    public required CogMetadata Metadata { get; init; }

    public required CogOverviewLevel Overview { get; init; }

    public CogOverzoomQuadrant? Quadrant { get; init; }

    public required string MetadataSource { get; init; }

    public RasterRenderSpec? RenderSpec { get; init; }
}
