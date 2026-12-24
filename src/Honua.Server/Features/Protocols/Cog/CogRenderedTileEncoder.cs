// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Rasters.Warp;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Protocols.Cog;

// Draws COG samples with render parameters. A stored tile becomes the same kind of block a reprojected one is read into.
internal static class CogRenderedTileEncoder
{
    // The bands a source read has to return; null reads them all.
    public static RasterBandSelection SelectBands(RasterRenderSpec spec) => new(RasterRenderRules.ReferencedBands(spec));

    public static (byte[] Data, string ContentType)? Encode(RasterBlock block, RasterRenderSpec spec, CogTileOutputFormat format)
        => RasterTileImageEncoder.Encode(
            RasterBlockRenderer.RenderRgba(block, spec, SelectBands(spec)),
            (block.Width, block.Height),
            format);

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
