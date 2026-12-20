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
    MisalignedGrid = 8,
    InvalidSource = 9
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
    public const string DefaultPromotionProcessId = "raster.resample";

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
        new() { Compression = "NONE", Predictor = 1, PixelType = "uint8", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "none_uint8.tif" },
        new() { Compression = "DEFLATE", Predictor = 1, PixelType = "uint8", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "deflate_pred1_uint8.tif" },
        new() { Compression = "LZW", Predictor = 1, PixelType = "uint8", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "lzw_pred1_uint8.tif" },
        new() { Compression = "LZW", Predictor = 2, PixelType = "uint8", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "lzw_pred2_uint8.tif" },
        new() { Compression = "LZW", Predictor = 2, PixelType = "uint8", BandCount = 3, PhotometricInterpretation = 2, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "lzw_pred2_rgb_uint8.tif" },
        new() { Compression = "LZW", Predictor = 1, PixelType = "uint16", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "lzw_pred1_uint16.tif" },
        new() { Compression = "LZW", Predictor = 2, PixelType = "uint16", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "lzw_pred2_uint16.tif" },
        new() { Compression = "LZW", Predictor = 2, PixelType = "uint8", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "lzw_pred2_uint8_multitile.tif" },
        new() { Compression = "ZSTD", Predictor = 1, PixelType = "uint8", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "zstd_pred1_uint8.tif" },
        new() { Compression = "ZSTD", Predictor = 2, PixelType = "uint16", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = DisplayAndScientificFormats, FixtureName = "zstd_pred2_uint16.tif" },
        new() { Compression = "JPEG", Predictor = 1, PixelType = "uint8", BandCount = 1, PhotometricInterpretation = 1, PlanarConfiguration = 1, Srid = 3857, OutputFormats = JpegOnlyFormats, FixtureName = "jpeg_gray_uint8.tif" },
        new() { Compression = "JPEG", Predictor = 1, PixelType = "uint8", BandCount = 3, PhotometricInterpretation = 2, PlanarConfiguration = 1, Srid = 3857, OutputFormats = JpegOnlyFormats, FixtureName = "jpeg_rgb_uint8.tif" },
        new() { Compression = "JPEG", Predictor = 1, PixelType = "uint8", BandCount = 3, PhotometricInterpretation = 6, PlanarConfiguration = 1, Srid = 3857, OutputFormats = JpegOnlyFormats, FixtureName = "jpeg_ycbcr_rgb_uint8.tif" }
    ];

    public static CogSupportEvaluation InvalidSource { get; } = new()
    {
        IsSupported = false,
        Disposition = CogSupportDisposition.InvalidSource,
        Code = "COG_INVALID_SOURCE",
        Reason = "The file's GeoTIFF header is malformed or uses a layout this server cannot read, such as a " +
            "rotated or sheared transform. Rebuild it with gdal_translate -of COG -co TILING_SCHEME=GoogleMapsCompatible."
    };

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

    public static CogSupportEvaluation EvaluateForWarpedServe(CogMetadata metadata, CogTileOutputFormat format)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.TileWidth <= 0 || metadata.TileHeight <= 0 || metadata.OverviewLevels.Length == 0)
        {
            return Unsupported(
                CogSupportDisposition.UntiledSource,
                "COG_UNTILED_SOURCE",
                "Managed COG tile serving requires an internally tiled GeoTIFF with at least one IFD.");
        }

        if (metadata.Srid <= 0)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedCrs,
                "COG_UNSUPPORTED_CRS",
                "Warped COG tile serving requires a positive source SRID.");
        }

        if (format != CogTileOutputFormat.Png)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedOutputFormat,
                "COG_UNSUPPORTED_OUTPUT_FORMAT",
                $"Warped COG tile serving supports PNG output only (requested {format}).");
        }

        return EvaluateCodecAndLayout(metadata)
            ?? EvaluateJpegLayout(metadata)
            ?? Supported();
    }

    // Whether any tile of the source can be served directly, whatever format a request asks for.
    public static CogSupportEvaluation EvaluateSource(CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        return EvaluateContainerStructure(metadata)
            ?? EvaluateCodecAndLayout(metadata)
            ?? EvaluateJpegLayout(metadata)
            ?? EvaluateGridAlignment(metadata)
            ?? Supported();
    }

    private static CogSupportEvaluation? EvaluateGridAlignment(CogMetadata metadata)
    {
        if (!CogWebMercatorGrid.IsKnown(metadata) || CogWebMercatorGrid.IsAligned(metadata))
        {
            return null;
        }

        return Unsupported(
            CogSupportDisposition.MisalignedGrid,
            "COG_MISALIGNED_GRID",
            "Managed COG tile serving requires the full-resolution tiles to sit on the WebMercatorQuad grid. " +
            "Rebuild the file with gdal_translate -of COG -co TILING_SCHEME=GoogleMapsCompatible, " +
            "or import it as a GeoTIFF raster instead.");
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
                $"Managed COG tile serving requires EPSG:3857 on the WebMercatorQuad grid (found EPSG:{metadata.Srid}). " +
                "Reproject the file before registering it, for example with gdalwarp -t_srs EPSG:3857 and " +
                "gdal_translate -of COG -co TILING_SCHEME=GoogleMapsCompatible, or import it as a GeoTIFF raster instead.");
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
            $"Pixel layout ({metadata.PixelType}, {metadata.BandCount} band(s), photometric {metadata.PhotometricInterpretation}) cannot be directly encoded as {format}. Request GeoTIFF instead.");
    }

    private static CogSupportEvaluation? EvaluateJpegLayout(CogMetadata metadata)
    {
        if (!string.Equals(metadata.Compression, "JPEG", StringComparison.Ordinal))
        {
            return null;
        }

        var validJpegLayout = metadata.BitsPerSample == 8
            && ((metadata.BandCount == 1 && metadata.PhotometricInterpretation is 0 or 1)
                || (metadata.BandCount == 3 && metadata.PhotometricInterpretation is 2 or 6));
        return validJpegLayout
            ? null
            : Unsupported(
                CogSupportDisposition.UnsupportedSampleLayout,
                "COG_UNSUPPORTED_JPEG_LAYOUT",
                "Managed JPEG COG serving supports 8-bit chunky grayscale, RGB, and YCbCr tiles only.");
    }

    private static CogSupportEvaluation EvaluateJpegCompatibility(CogMetadata metadata, CogTileOutputFormat format)
    {
        if (EvaluateJpegLayout(metadata) is { } layoutFailure)
        {
            return layoutFailure;
        }

        if (format != CogTileOutputFormat.Jpeg)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedOutputFormat,
                "COG_JPEG_TRANSCODE_UNSUPPORTED",
                "JPEG-compressed COGs are served directly as jpg without transcoding. Request .jpg instead.");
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
        string reason)
    {
        return new CogSupportEvaluation
        {
            IsSupported = false,
            Disposition = disposition,
            Code = code,
            Reason = reason,
            PromotionProcessId = DefaultPromotionProcessId
        };
    }
}
