// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Rasters.Warp;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Protocols.Cog;

internal readonly record struct CogRenderedTileRequest(
    RasterBlock Block,
    CogMetadata Source,
    (RasterRenderSpec Spec, CogTileOutputFormat Format) Output);

// Draws COG samples with render parameters. A stored tile becomes the same kind of block a reprojected one is read into.
internal static class CogRenderedTileEncoder
{
    private const int MinIsWhite = 0;
    private const int MinIsBlack = 1;
    private const int Rgb = 2;

    // The bands a source read has to return; null reads them all.
    public static RasterBandSelection SelectBands(RasterRenderSpec spec) => new(RasterRenderRules.ReferencedBands(spec));

    public static (byte[] Data, string ContentType)? Encode(
        RasterBlock block,
        CogMetadata source,
        (RasterRenderSpec Spec, CogTileOutputFormat Format) output)
        => Encode(new CogRenderedTileRequest(block, source, output), CancellationToken.None);

    public static (byte[] Data, string ContentType)? Encode(
        CogRenderedTileRequest request,
        CancellationToken cancellationToken)
    {
        var (spec, format) = request.Output;
        var rgba = RasterBlockRenderer.RenderRgba(
            new RasterRenderInput(request.Block, ApplyPolarity(spec, request.Source), SelectBands(spec)),
            cancellationToken);
        if (format == CogTileOutputFormat.Jpeg)
        {
            DrawOverBlack(rgba);
        }

        return RasterTileImageEncoder.Encode(rgba, (request.Block.Width, request.Block.Height), format);
    }

    // Blending whole numbers gives fractions the file cannot store, which a colour given per value would miss. The mask
    // already hides missing samples, and a blended value may equal the nodata code by chance.
    public static RasterBlock AtStoredPrecision(RasterBlock block)
        => block.SourceSampleType is RasterSampleType.Floating32 or RasterSampleType.Floating64
            ? block with { NoData = null }
            : block with { NoData = null, Bands = block.Bands.Select(static band => Array.ConvertAll(band, Math.Round)).ToArray() };

    // Palette entries, inks and luma-chroma values are not colours. A decoded JPEG tile is RGB whatever the file stores.
    public static RasterRenderError? FindColourModelError(RasterRenderSpec spec, CogMetadata source)
        => IsMapped(spec) || source.PhotometricInterpretation is MinIsWhite or MinIsBlack or Rgb || source.Compression.Equals("JPEG", StringComparison.OrdinalIgnoreCase)
            ? null
            : new RasterRenderError(
                RasterRenderErrorCodes.RescaleRequired,
                "The file does not store grey or RGB samples; add 'rescale', 'colormap' or 'expression' to map the stored numbers to colours.");

    // Values the caller maps to colours are the stored numbers; only an unmapped picture follows the file's polarity.
    private static RasterRenderSpec ApplyPolarity(RasterRenderSpec spec, CogMetadata source)
        => source.PhotometricInterpretation == MinIsWhite && !IsMapped(spec)
            ? spec with { Rescale = [Inverted, Inverted, Inverted, new RasterRescaleRange(byte.MinValue, byte.MaxValue)] }
            : spec;

    // Only colours have a polarity; a fourth band is the opacity.
    private static RasterRescaleRange Inverted => new(byte.MaxValue, byte.MinValue);

    private static bool IsMapped(RasterRenderSpec spec)
        => spec.Expression is not null || spec.Rescale is { Count: > 0 } || spec.ColormapName is not null
            || spec.Colormap is not null || spec.ColormapIntervals is not null;

    // JPEG has no opacity.
    private static void DrawOverBlack(byte[] rgba)
    {
        for (var pixel = 0; pixel < rgba.Length; pixel += 4)
        {
            var alpha = rgba[pixel + 3];
            for (var channel = pixel; alpha != byte.MaxValue && channel < pixel + 3; channel++)
            {
                rgba[channel] = (byte)(rgba[channel] * alpha / byte.MaxValue);
            }
        }
    }

    // Null when the samples do not fill the declared tile.
    public static RasterBlock? ToBlock(byte[] samples, CogMetadata metadata, RasterRenderSpec spec)
    {
        var bytesPerSample = metadata.BitsPerSample / 8;
        var pixelCount = checked(metadata.TileWidth * metadata.TileHeight);
        var stride = metadata.BandCount * bytesPerSample;
        if (samples.Length < (long)pixelCount * stride)
        {
            return null;
        }

        var bandNumbers = SelectBands(spec).BandNumbers ?? Enumerable.Range(1, metadata.BandCount).ToArray();
        var bands = bandNumbers.Select(band => ReadBand(samples, metadata, (band - 1) * bytesPerSample)).ToArray();
        var mask = new byte[pixelCount];
        Array.Fill(mask, byte.MaxValue);
        return new RasterBlock
        {
            Width = metadata.TileWidth,
            Height = metadata.TileHeight,
            Bands = bands,
            Mask = mask,
            SourceSampleType = CogSampleReader.SampleType(metadata),
            BandNames = bandNumbers.Select(static band => (string?)$"b{band}").ToArray(),
            NoData = spec.NoData is { } noData ? CogNoData.AtSamplePrecision(metadata, noData) : CogNoData.ParseFinite(metadata),
        };
    }

    private static double[] ReadBand(byte[] samples, CogMetadata metadata, int bandOffset)
    {
        var stride = metadata.BandCount * metadata.BitsPerSample / 8;
        var plane = new double[metadata.TileWidth * metadata.TileHeight];
        for (var pixel = 0; pixel < plane.Length; pixel++)
        {
            plane[pixel] = CogSampleReader.Read(samples, (pixel * stride) + bandOffset, metadata);
        }

        return plane;
    }
}
