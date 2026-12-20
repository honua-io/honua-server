// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogWarpedTileReader
{
    internal static byte[]? EncodeBlockPng(RasterBlock block)
    {
        var pixelCount = block.Width * block.Height;
        if (block.Bands.Count is not (1 or 3) || block.Mask.Length < pixelCount)
        {
            return null;
        }

        var rgba = new byte[pixelCount * 4];
        var scale = block.SourceSampleType == RasterSampleType.Unsigned16 ? 255.0 / 65535.0 : 1.0;
        for (var i = 0; i < pixelCount; i++)
        {
            var r = ToByte(block.Bands[0][i] * scale);
            var g = block.Bands.Count == 3 ? ToByte(block.Bands[1][i] * scale) : r;
            var b = block.Bands.Count == 3 ? ToByte(block.Bands[2][i] * scale) : r;
            var o = i * 4;
            rgba[o] = r;
            rgba[o + 1] = g;
            rgba[o + 2] = b;
            rgba[o + 3] = block.Mask[i];
        }

        return PngEncoder.Encode(rgba, block.Width, block.Height);
    }

    private static void CopyTileIntoBands(
        CogMetadata metadata,
        CogOverviewLevel overview,
        (byte[] RawTile, SourceTileCoord Coord, AssembledPlanes Assembled) target)
    {
        var predictor = overview.Predictor > 0 ? overview.Predictor : metadata.Predictor;
        var layout = new TilePixelLayout(metadata.TileWidth, metadata.BandCount, metadata.BitsPerSample, predictor, metadata.IsLittleEndian);
        var (decoded, contentType) = TileDecompressor.Decompress(target.RawTile, metadata.Compression, layout);
        if (contentType == "image/jpeg" && CogTileDecoder.TryDecodeJpegForRender(decoded, contentType, metadata) is { } jpeg)
        {
            (decoded, metadata) = jpeg;
        }

        var bytesPerSample = Math.Max(1, metadata.BitsPerSample / 8);
        var dstX0 = (target.Coord.Col * metadata.TileWidth) - target.Assembled.OriginX;
        var dstY0 = (target.Coord.Row * metadata.TileHeight) - target.Assembled.OriginY;
        var bandCount = Math.Min(metadata.BandCount, target.Assembled.Bands.Count);
        for (var y = 0; y < metadata.TileHeight; y++)
        {
            for (var x = 0; x < metadata.TileWidth; x++)
            {
                var dstIdx = ((dstY0 + y) * target.Assembled.Width) + dstX0 + x;
                for (var b = 0; b < bandCount; b++)
                {
                    var offset = (((y * metadata.TileWidth) + x) * metadata.BandCount + b) * bytesPerSample;
                    target.Assembled.Bands[b][dstIdx] = ReadSample(decoded, offset, metadata);
                }
            }
        }
    }

    private static RasterBlock BuildRasterBlock(
        RasterWindowRequest request,
        CogMetadata metadata,
        AssembledPlanes assembled,
        SampleCoordinateGrid sampleGrid)
    {
        var shifted = new SampleCoordinateGrid
        {
            OutputWidth = sampleGrid.OutputWidth,
            OutputHeight = sampleGrid.OutputHeight,
            SourceX = sampleGrid.SourceX.Select(x => x - assembled.OriginX).ToArray(),
            SourceY = sampleGrid.SourceY.Select(y => y - assembled.OriginY).ToArray(),
        };
        var noData = request.NoDataOverride ?? ParseNoData(metadata.NoData);
        var selectedBands = request.BandIndexes is { Count: > 0 } indexes
            ? indexes.Where(b => b >= 1 && b <= assembled.Bands.Count).Select(b => b - 1).ToArray()
            : Enumerable.Range(0, assembled.Bands.Count).ToArray();
        var resampledBands = new List<double[]>(selectedBands.Length);
        byte[]? mask = null;
        foreach (var b in selectedBands)
        {
            var plane = new SourceRasterPlane { Width = assembled.Width, Height = assembled.Height, Samples = assembled.Bands[b], NoData = noData };
            var resampled = RasterWarpResampler.ResamplePlane(plane, shifted, request.Resampling);
            resampledBands.Add(resampled.Values);
            mask ??= resampled.Mask;
        }

        return new RasterBlock
        {
            Width = sampleGrid.OutputWidth,
            Height = sampleGrid.OutputHeight,
            Bands = resampledBands,
            Mask = mask ?? [],
            SourceSampleType = MapSampleType(metadata),
            BandNames = selectedBands.Select(static i => (string?)$"b{i + 1}").ToArray(),
            NoData = noData,
        };
    }

    private static double ReadSample(byte[] buffer, int offset, CogMetadata metadata)
    {
        var size = Math.Max(1, metadata.BitsPerSample / 8);
        if (offset < 0 || offset + size > buffer.Length)
        {
            return double.NaN;
        }

        var span = buffer.AsSpan(offset, size);
        return (metadata.PixelType, metadata.BitsPerSample) switch
        {
            ("int8", _) => (sbyte)span[0],
            (_, 8) => span[0],
            ("int16", _) => metadata.IsLittleEndian ? BinaryPrimitives.ReadInt16LittleEndian(span) : BinaryPrimitives.ReadInt16BigEndian(span),
            (_, 16) => metadata.IsLittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span),
            ("int32", _) => metadata.IsLittleEndian ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span),
            ("uint32", _) => metadata.IsLittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span),
            (_, 32) => metadata.IsLittleEndian ? BinaryPrimitives.ReadSingleLittleEndian(span) : BinaryPrimitives.ReadSingleBigEndian(span),
            (_, 64) => metadata.IsLittleEndian ? BinaryPrimitives.ReadDoubleLittleEndian(span) : BinaryPrimitives.ReadDoubleBigEndian(span),
            _ => double.NaN,
        };
    }

    private static RasterSampleType MapSampleType(CogMetadata metadata) => (metadata.PixelType, metadata.BitsPerSample) switch
    {
        ("int8", _) => RasterSampleType.Signed8,
        ("uint16", _) or (_, 16) => RasterSampleType.Unsigned16,
        ("int16", _) => RasterSampleType.Signed16,
        ("uint32", _) => RasterSampleType.Unsigned32,
        ("int32", _) => RasterSampleType.Signed32,
        ("float32", _) or (_, 32) => RasterSampleType.Floating32,
        ("float64", _) or (_, 64) => RasterSampleType.Floating64,
        _ => RasterSampleType.Unsigned8,
    };

    private static double? ParseNoData(string? raw)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static byte ToByte(double value) => double.IsFinite(value) ? (byte)Math.Clamp(Math.Round(value), 0, 255) : (byte)0;
}
