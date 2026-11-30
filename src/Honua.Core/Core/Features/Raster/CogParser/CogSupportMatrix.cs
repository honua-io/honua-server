// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.CogParser;

public enum CogTileOutputFormat
{
    Png = 0,
    Jpeg = 1,
    WebP = 2,
    Tiff = 3,
    Cog = 4,
    Raw = 5
}

public enum CogSupportDisposition
{
    DirectServe = 0,
    UnsupportedCrs = 1,
    UnsupportedTileMatrixSet = 2,
    UnsupportedCompression = 3,
    UnsupportedPredictor = 4,
    UntiledSource = 5,
    UnsupportedSampleLayout = 6,
    UnsupportedOutputFormat = 7,
    MisalignedGrid = 8
}

public sealed record CogSupportMatrixCell
{
    public required string Compression { get; init; }

    public required int Predictor { get; init; }

    public required string PixelType { get; init; }

    public required int BandCount { get; init; }

    public required int PhotometricInterpretation { get; init; }

    public required int PlanarConfiguration { get; init; }

    public required int Srid { get; init; }

    public required CogTileOutputFormat[] OutputFormats { get; init; }

    public required string FixtureName { get; init; }
}

public sealed record CogSupportEvaluation
{
    public required bool IsSupported { get; init; }

    public required CogSupportDisposition Disposition { get; init; }

    public required string Code { get; init; }

    public required string Reason { get; init; }

    public string? PromotionProcessId { get; init; }
}

public static class CogSupportMatrix
{
    public const string DefaultPromotionProcessId = "raster-resample";

    private static readonly CogTileOutputFormat[] DisplayAndScientificFormats =
        [CogTileOutputFormat.Png, CogTileOutputFormat.Jpeg, CogTileOutputFormat.WebP, CogTileOutputFormat.Tiff, CogTileOutputFormat.Cog];

    private static readonly CogTileOutputFormat[] JpegOnlyFormats = [CogTileOutputFormat.Jpeg];

    public static IReadOnlyList<string> SupportedTileMatrixSets { get; } =
        ["WebMercatorQuad", "GoogleMapsCompatible"];

    public static IReadOnlyList<string> SupportedCompressions { get; } =
        ["NONE", "DEFLATE", "LZW", "ZSTD", "JPEG"];

    public static IReadOnlyList<int> SupportedPredictors { get; } = [1, 2];

    public static IReadOnlyList<CogSupportMatrixCell> SupportedCells { get; } =
    [
        CreateCell("NONE", 1, "uint8", 1, 1, DisplayAndScientificFormats, "none_uint8.tif"),
        CreateCell("DEFLATE", 1, "uint8", 1, 1, DisplayAndScientificFormats, "deflate_pred1_uint8.tif"),
        CreateCell("LZW", 1, "uint8", 1, 1, DisplayAndScientificFormats, "lzw_pred1_uint8.tif"),
        CreateCell("LZW", 2, "uint8", 1, 1, DisplayAndScientificFormats, "lzw_pred2_uint8.tif"),
        CreateCell("LZW", 2, "uint8", 3, 2, DisplayAndScientificFormats, "lzw_pred2_rgb_uint8.tif"),
        CreateCell("LZW", 1, "uint16", 1, 1, DisplayAndScientificFormats, "lzw_pred1_uint16.tif"),
        CreateCell("LZW", 2, "uint16", 1, 1, DisplayAndScientificFormats, "lzw_pred2_uint16.tif"),
        CreateCell("LZW", 2, "uint8", 1, 1, DisplayAndScientificFormats, "lzw_pred2_uint8_multitile.tif"),
        CreateCell("ZSTD", 1, "uint8", 1, 1, DisplayAndScientificFormats, "zstd_pred1_uint8.tif"),
        CreateCell("ZSTD", 2, "uint16", 1, 1, DisplayAndScientificFormats, "zstd_pred2_uint16.tif"),
        CreateCell("JPEG", 1, "uint8", 1, 1, JpegOnlyFormats, "jpeg_gray_uint8.tif"),
        CreateCell("JPEG", 1, "uint8", 3, 2, JpegOnlyFormats, "jpeg_rgb_uint8.tif"),
        CreateCell("JPEG", 1, "uint8", 3, 6, JpegOnlyFormats, "jpeg_ycbcr_rgb_uint8.tif")
    ];

    public static bool IsSupportedTileMatrixSet(string? tileMatrixSetId)
    {
        if (string.IsNullOrWhiteSpace(tileMatrixSetId))
        {
            return false;
        }

        return string.Equals(tileMatrixSetId, "WebMercatorQuad", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tileMatrixSetId, "GoogleMapsCompatible", StringComparison.OrdinalIgnoreCase);
    }

    public static CogSupportEvaluation EvaluateTileMatrixSet(string? tileMatrixSetId)
    {
        if (IsSupportedTileMatrixSet(tileMatrixSetId))
        {
            return Supported();
        }

        return Unsupported(
            CogSupportDisposition.UnsupportedTileMatrixSet,
            "COG_UNSUPPORTED_TMS",
            $"Tile matrix set '{tileMatrixSetId}' is not directly supported for managed COG serving. Supported gridsets: WebMercatorQuad, GoogleMapsCompatible.");
    }

    public static CogSupportEvaluation Evaluate(CogMetadata metadata, CogTileOutputFormat format)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        return EvaluateContainerStructure(metadata)
            ?? EvaluateCodecAndLayout(metadata)
            ?? EvaluateFormatCompatibility(metadata, format);
    }

    private static CogSupportEvaluation? EvaluateContainerStructure(CogMetadata metadata)
    {
        if (metadata.TileWidth <= 0 || metadata.TileHeight <= 0 || metadata.OverviewLevels.Length == 0)
        {
            return Unsupported(
                CogSupportDisposition.UntiledSource,
                "COG_UNTILED_SOURCE",
                "Managed COG tile serving requires an internally tiled GeoTIFF with at least one IFD.");
        }

        if (metadata.Srid != 3857)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedCrs,
                "COG_UNSUPPORTED_CRS",
                $"Managed COG direct tile serving requires EPSG:3857 (found EPSG:{metadata.Srid}). Reproject via durable GDAL geoprocessing.");
        }

        return null;
    }

    private static CogSupportEvaluation? EvaluateCodecAndLayout(CogMetadata metadata)
    {
        if (!TileDecompressor.IsSupported(metadata.Compression))
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedCompression,
                "COG_UNSUPPORTED_COMPRESSION",
                $"Compression '{metadata.Compression}' is not supported for managed COG tile serving.");
        }

        if (metadata.Predictor is not (0 or 1 or 2))
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedPredictor,
                "COG_UNSUPPORTED_PREDICTOR",
                $"TIFF predictor {metadata.Predictor} is not supported for managed COG tile serving. Prepare sources with predictor 1 or 2.");
        }

        if (metadata.PlanarConfiguration != 1)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedSampleLayout,
                "COG_UNSUPPORTED_PLANAR_LAYOUT",
                $"PlanarConfiguration {metadata.PlanarConfiguration} is not supported for managed COG tile serving. Only chunky (1) tiles are directly served.");
        }

        return null;
    }

    private static CogSupportEvaluation EvaluateFormatCompatibility(CogMetadata metadata, CogTileOutputFormat format)
    {
        if (string.Equals(metadata.Compression, "JPEG", StringComparison.Ordinal))
        {
            return EvaluateJpegCompatibility(metadata, format);
        }

        if (format is CogTileOutputFormat.Tiff or CogTileOutputFormat.Cog or CogTileOutputFormat.Raw)
        {
            return Supported();
        }

        if (CogTileEncoder.CanEncodeDisplaySamples(metadata))
        {
            return Supported();
        }

        return Unsupported(
            CogSupportDisposition.UnsupportedOutputFormat,
            "COG_UNSUPPORTED_OUTPUT_FORMAT",
            $"Pixel layout ({metadata.PixelType}, {metadata.BandCount} band(s), photometric {metadata.PhotometricInterpretation}) cannot be directly encoded as {format}. Request GeoTIFF or promote to durable GDAL rendering.");
    }

    private static CogSupportEvaluation EvaluateJpegCompatibility(CogMetadata metadata, CogTileOutputFormat format)
    {
        var validJpegLayout = metadata.BitsPerSample == 8
            && ((metadata.BandCount == 1 && metadata.PhotometricInterpretation is 0 or 1)
                || (metadata.BandCount == 3 && metadata.PhotometricInterpretation is 2 or 6));
        if (!validJpegLayout)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedSampleLayout,
                "COG_UNSUPPORTED_JPEG_LAYOUT",
                "Managed JPEG COG serving supports 8-bit chunky grayscale, RGB, and YCbCr tiles only.");
        }

        if (format != CogTileOutputFormat.Jpeg)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedOutputFormat,
                "COG_JPEG_TRANSCODE_UNSUPPORTED",
                "JPEG-compressed COGs are served directly as jpg without transcoding. Request .jpg or promote to durable GDAL rendering.");
        }

        return Supported();
    }

    private static CogSupportEvaluation Supported() => new()
    {
        IsSupported = true,
        Disposition = CogSupportDisposition.DirectServe,
        Code = "COG_DIRECT_SERVE",
        Reason = "Supported for direct managed COG tile serving."
    };

    private static CogSupportEvaluation Unsupported(
        CogSupportDisposition disposition,
        string code,
        string reason) => new()
        {
            IsSupported = false,
            Disposition = disposition,
            Code = code,
            Reason = reason,
            PromotionProcessId = DefaultPromotionProcessId
        };

    private static CogSupportMatrixCell CreateCell(
        string compression,
        int predictor,
        string pixelType,
        int bandCount,
        int photometricInterpretation,
        CogTileOutputFormat[] outputFormats,
        string fixtureName) => new()
        {
            Compression = compression,
            Predictor = predictor,
            PixelType = pixelType,
            BandCount = bandCount,
            PhotometricInterpretation = photometricInterpretation,
            PlanarConfiguration = 1,
            Srid = 3857,
            OutputFormats = outputFormats,
            FixtureName = fixtureName
        };
}
