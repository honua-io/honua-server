// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;

namespace Honua.Core.Features.Raster.CogParser;

public static class CogSupportMatrix
{
    public const string DefaultPromotionProcessId = "raster.resample";

    private static readonly CogTileOutputFormat[] DisplayAndScientificFormats =
        [CogTileOutputFormat.Png, CogTileOutputFormat.Jpeg, CogTileOutputFormat.WebP, CogTileOutputFormat.Tiff, CogTileOutputFormat.Cog];

    private static readonly CogTileOutputFormat[] JpegOnlyFormats = [CogTileOutputFormat.Jpeg];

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

    // GoogleMapsCompatible is the well-known alias of WebMercatorQuad; every other set must be registered.
    public static string? ResolveTileMatrixSetId(string? requestedId, ITileMatrixSetRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (string.IsNullOrWhiteSpace(requestedId))
        {
            return null;
        }

        if (string.Equals(requestedId, "GoogleMapsCompatible", StringComparison.OrdinalIgnoreCase))
        {
            return TileMatrixSetRegistry.WebMercatorQuadId;
        }

        return registry.TryGet(requestedId, out var entry) ? entry.Id : null;
    }

    public static CogSupportEvaluation UnregisteredTileMatrixSet(string? requestedId, ITileMatrixSetRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return Unsupported(
            CogSupportDisposition.UnsupportedTileMatrixSet,
            "COG_UNSUPPORTED_TMS",
            $"Tile matrix set '{requestedId}' is not registered on this server. Registered sets: " +
            $"{string.Join(", ", registry.All.Select(static entry => entry.Id))}. Add others under TileMatrixSets:Catalog or TileMatrixSets:Custom.");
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
        if (EvaluateWarpedSource(metadata) is { } sourceFailure)
        {
            return sourceFailure;
        }

        var encodable = format switch
        {
            CogTileOutputFormat.Raw => false,
            CogTileOutputFormat.Tiff or CogTileOutputFormat.Cog => true,
            _ => IsJpeg(metadata) || CogTileEncoder.CanEncodeDisplaySamples(metadata),
        };
        return encodable
            ? Supported()
            : Unsupported(
                CogSupportDisposition.UnsupportedOutputFormat,
                "COG_UNSUPPORTED_OUTPUT_FORMAT",
                $"{metadata.PixelType} samples cannot be encoded as {format} without a rendering rule. Request format=tiff to receive the sample values.");
    }

    // Render parameters map any readable samples to colours, so the source needs no display layout of its own.
    public static CogSupportEvaluation EvaluateForRender(CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return EvaluateContainerStructure(metadata)
            ?? EvaluateCodecAndLayout(metadata)
            ?? EvaluateJpegLayout(metadata)
            ?? EvaluateSampleType(metadata)
            ?? Supported();
    }

    public static CogSupportEvaluation EvaluateForWarpedRender(CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return EvaluateWarpedLayout(metadata) ?? Supported();
    }

    // Whether any tile of the source can be served, directly or reprojected, whatever format a request asks for.
    public static CogSupportEvaluation EvaluateSource(CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!IsOnWebMercatorGrid(metadata))
        {
            return EvaluateTileIndex(metadata) ?? EvaluateWarpedSource(metadata) ?? Supported();
        }

        return EvaluateTileIndex(metadata)
            ?? EvaluateGeoreferencing(metadata)
            ?? EvaluateMasks(metadata)
            ?? EvaluateContainerStructure(metadata)
            ?? EvaluateCodecAndLayout(metadata)
            ?? EvaluateJpegLayout(metadata)
            ?? Supported();
    }

    // True when stored tiles can be handed out unchanged. A 3857 source without a usable extent keeps the direct path.
    public static bool IsOnWebMercatorGrid(CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.Srid == 3857
            && (!CogWebMercatorGrid.IsKnown(metadata) || CogWebMercatorGrid.IsAligned(metadata))
            && metadata.OverviewLevels.All(level => TileSizeOf(metadata, level) == (metadata.TileWidth, metadata.TileHeight));
    }

    // Overviews may be stored in smaller tiles than the full-resolution image.
    public static CogMetadata DescribeLevel(CogMetadata metadata, CogOverviewLevel level)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(level);
        var (width, height) = TileSizeOf(metadata, level);
        return metadata with { TileWidth = width, TileHeight = height };
    }

    private static (int Width, int Height) TileSizeOf(CogMetadata metadata, CogOverviewLevel level)
        => level is { TileWidth: > 0, TileHeight: > 0 } ? (level.TileWidth, level.TileHeight) : (metadata.TileWidth, metadata.TileHeight);

    private static CogSupportEvaluation? EvaluateWarpedSource(CogMetadata metadata)
        => EvaluateWarpedLayout(metadata) ?? EvaluateWarpedBands(metadata);

    private static CogSupportEvaluation? EvaluateWarpedLayout(CogMetadata metadata)
    {
        if (EvaluateTiling(metadata) is { } untiled)
        {
            return untiled;
        }

        if (metadata.Srid <= 0)
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedCrs,
                "COG_UNSUPPORTED_CRS",
                "The file does not declare an EPSG coordinate reference system, so its tiles cannot be placed on a map. " +
                "Assign one, for example with gdal_translate -a_srs EPSG:<code> -of COG.");
        }

        return EvaluateGeoreferencing(metadata)
            ?? EvaluateMasks(metadata)
            ?? EvaluateCodecAndLayout(metadata)
            ?? EvaluateJpegLayout(metadata)
            ?? EvaluateSampleType(metadata);
    }

    // Drawing a file without its mask would show hidden pixels as data.
    private static CogSupportEvaluation? EvaluateMasks(CogMetadata metadata)
        => metadata.OverviewLevels.All(static level => level.Mask is not { } mask
            || (mask.IsUsable && mask.Compression != "JPEG" && TileDecompressor.IsSupported(mask.Compression)))
            ? null
            : Unsupported(
                CogSupportDisposition.UnsupportedSampleLayout,
                "COG_UNSUPPORTED_MASK",
                "The file has an internal mask that cannot be read: it must be one bit per pixel, tiled like its image and compressed without JPEG. Rebuild it with gdal_translate -of COG.");

    private static CogSupportEvaluation? EvaluateGeoreferencing(CogMetadata metadata)
    {
        var extent = metadata.Extent;
        var isPixelGrid = (extent.XMin, extent.YMin, extent.XMax, extent.YMax).Equals((0d, 0d, (double)metadata.Width, (double)metadata.Height));
        return !isPixelGrid && extent.XMax > extent.XMin && extent.YMax > extent.YMin
            ? null
            : Unsupported(
                CogSupportDisposition.InvalidSource,
                "COG_NOT_GEOREFERENCED",
                "The file has no geotransform, so its pixels cannot be placed on a map. Warp files that only carry ground control points, for example with gdalwarp -of COG.");
    }

    private static CogSupportEvaluation? EvaluateSampleType(CogMetadata metadata)
        => metadata.PixelType is "uint8" or "int8" or "uint16" or "int16" or "uint32" or "int32" or "float32" or "float64"
            ? null
            : Unsupported(
                CogSupportDisposition.UnsupportedSampleLayout,
                "COG_UNSUPPORTED_SAMPLE_TYPE",
                $"Sample type {metadata.PixelType} cannot be drawn or reprojected without losing precision. " +
                "Convert the file to an 8-, 16- or 32-bit integer or a floating-point type, for example with gdal_translate -ot Float64 -of COG.");

    private static CogSupportEvaluation? EvaluateWarpedBands(CogMetadata metadata)
    {
        var supportedBands = IsJpeg(metadata)
            || (metadata.BandCount == 1 && metadata.PhotometricInterpretation is 0 or 1)
            || (metadata.BandCount == 3 && metadata.PhotometricInterpretation == 2);
        return supportedBands
            ? null
            : Unsupported(
                CogSupportDisposition.UnsupportedSampleLayout,
                "COG_UNSUPPORTED_BAND_LAYOUT",
                $"Reprojected COG tiles support one grayscale band or three RGB bands (found {metadata.BandCount} band(s), photometric {metadata.PhotometricInterpretation}). " +
                "Select the bands before registering, for example with gdal_translate -b 1 -b 2 -b 3 -colorinterp red,green,blue -of COG.");
    }

    private static bool IsJpeg(CogMetadata metadata)
        => string.Equals(metadata.Compression, "JPEG", StringComparison.Ordinal);

    private static CogSupportEvaluation? EvaluateTiling(CogMetadata metadata)
        => metadata.TileWidth > 0 && metadata.TileHeight > 0 && metadata.OverviewLevels.Length > 0
            ? null
            : Unsupported(
                CogSupportDisposition.UntiledSource,
                "COG_UNTILED_SOURCE",
                "Managed COG tile serving requires an internally tiled GeoTIFF with at least one IFD.");

    // A striped file has no tile index at all; a truncated one cannot serve every tile.
    private static CogSupportEvaluation? EvaluateTileIndex(CogMetadata metadata)
    {
        if (EvaluateTiling(metadata) is { } untiled)
        {
            return untiled;
        }

        return metadata.OverviewLevels.All(level => HasWholeTileIndex(metadata, level))
            ? null
            : Unsupported(
                CogSupportDisposition.UntiledSource,
                "COG_UNTILED_SOURCE",
                "The file is not internally tiled or its tile index is incomplete. Rebuild it with gdal_translate -of COG.");
    }

    private static bool HasWholeTileIndex(CogMetadata metadata, CogOverviewLevel level)
    {
        var (tileWidth, tileHeight) = TileSizeOf(metadata, level);
        var expected = (((long)level.Width + tileWidth - 1) / tileWidth) * (((long)level.Height + tileHeight - 1) / tileHeight);
        return expected > 0 && level.TileOffsets.Length >= expected && level.TileByteCounts.Length >= expected
            && (level.Mask is not { IsUsable: true } mask || (mask.TileOffsets.Length >= expected && mask.TileByteCounts.Length >= expected));
    }

    private static CogSupportEvaluation? EvaluateContainerStructure(CogMetadata metadata)
    {
        if (EvaluateTiling(metadata) is { } untiled)
        {
            return untiled;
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

        if (metadata.OverviewLevels.Any(level => level.Compression is { } stored && !string.Equals(stored, metadata.Compression, StringComparison.Ordinal)))
        {
            return Unsupported(
                CogSupportDisposition.UnsupportedCompression,
                "COG_MIXED_COMPRESSION",
                "The overviews use a different compression from the full-resolution image. Rebuild the file with one compression, for example with gdal_translate -of COG -co COMPRESS=DEFLATE.");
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
        if (IsJpeg(metadata))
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
        if (!IsJpeg(metadata))
        {
            return null;
        }

        var validJpegLayout = metadata.BitsPerSample == 8
            && ((metadata.BandCount == 1 && metadata.PhotometricInterpretation == 1)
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
