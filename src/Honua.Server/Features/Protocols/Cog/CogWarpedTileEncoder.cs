// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Server.Features.Protocols.Cog;

// Encodes a reprojected block with the encoders stored tiles use, so both paths render samples alike.
internal static class CogWarpedTileEncoder
{
    public static (byte[] Data, string ContentType)? Encode(
        RasterBlock block,
        CogMetadata source,
        (CogTileOutputFormat Format, RasterExtent Extent) output)
    {
        var layout = DescribeBlock(block, source);
        var samples = ToChunkySamples(block);
        if (output.Format is CogTileOutputFormat.Tiff or CogTileOutputFormat.Cog)
        {
            return CogTiffTileEncoder.Encode(samples, layout, output.Extent) is { } tiff ? (tiff, "image/tiff") : null;
        }

        if (CogTileEncoder.DecodeToRgba8888(samples, layout, block.Mask) is not { } rgba)
        {
            return null;
        }

        return output.Format switch
        {
            CogTileOutputFormat.Png => (PngEncoder.Encode(rgba, block.Width, block.Height), "image/png"),
            CogTileOutputFormat.Jpeg => WithContentType(CogTileDecoder.EncodeRgbaWithSkia(rgba, (block.Width, block.Height), output.Format), "image/jpeg"),
            CogTileOutputFormat.WebP => WithContentType(CogTileDecoder.EncodeRgbaWithSkia(rgba, (block.Width, block.Height), output.Format), "image/webp"),
            _ => null,
        };
    }

    private static (byte[] Data, string ContentType)? WithContentType(byte[]? data, string contentType)
        => data is null ? null : (data, contentType);

    private static CogMetadata DescribeBlock(RasterBlock block, CogMetadata source) => source with
    {
        TileWidth = block.Width,
        TileHeight = block.Height,
        BandCount = block.Bands.Count,
        PhotometricInterpretation = block.Bands.Count == 3 ? 2 : source.PhotometricInterpretation,
        Compression = "NONE",
        Predictor = 1,
        IsLittleEndian = true,
    };

    private static byte[] ToChunkySamples(RasterBlock block)
    {
        var bandCount = block.Bands.Count;
        var sampleBytes = SampleBytes(block.SourceSampleType);
        var samples = new byte[checked(block.Width * block.Height * bandCount * sampleBytes)];
        for (var band = 0; band < bandCount; band++)
        {
            var values = block.Bands[band];
            for (var i = 0; i < values.Length; i++)
            {
                // Integer types have no spare code, so without a nodata value their uncovered pixels stay zero.
                var value = block.Mask[i] == 0 && block.NoData is null ? double.NaN : values[i];
                WriteSample(samples.AsSpan(((i * bandCount) + band) * sampleBytes, sampleBytes), value, block.SourceSampleType);
            }
        }

        return samples;
    }

    private static int SampleBytes(RasterSampleType type) => type switch
    {
        RasterSampleType.Unsigned8 or RasterSampleType.Signed8 => 1,
        RasterSampleType.Unsigned16 or RasterSampleType.Signed16 => 2,
        RasterSampleType.Floating64 => 8,
        _ => 4,
    };

    // Clamping keeps a nodata code outside the sample range from wrapping to a valid value.
    private static void WriteSample(Span<byte> target, double value, RasterSampleType type)
    {
        switch (type)
        {
            case RasterSampleType.Unsigned8:
                target[0] = (byte)Math.Clamp(Math.Round(value), byte.MinValue, byte.MaxValue);
                break;
            case RasterSampleType.Signed8:
                target[0] = unchecked((byte)(sbyte)Math.Clamp(Math.Round(value), sbyte.MinValue, sbyte.MaxValue));
                break;
            case RasterSampleType.Unsigned16:
                BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)Math.Clamp(Math.Round(value), ushort.MinValue, ushort.MaxValue));
                break;
            case RasterSampleType.Signed16:
                BinaryPrimitives.WriteInt16LittleEndian(target, (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue));
                break;
            case RasterSampleType.Unsigned32:
                BinaryPrimitives.WriteUInt32LittleEndian(target, (uint)Math.Clamp(Math.Round(value), uint.MinValue, uint.MaxValue));
                break;
            case RasterSampleType.Signed32:
                BinaryPrimitives.WriteInt32LittleEndian(target, (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue));
                break;
            case RasterSampleType.Floating32:
                BinaryPrimitives.WriteSingleLittleEndian(target, (float)value);
                break;
            default:
                BinaryPrimitives.WriteDoubleLittleEndian(target, value);
                break;
        }
    }
}
