// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.CogParser;

public static class CogTileEncoder
{
    // Returns true when the COG metadata describes a chunky unsigned 8- or 16-bit grayscale or RGB
    // tile layout supported by the shared display encoders.
    public static bool CanEncodeDisplaySamples(CogMetadata metadata)
        => metadata.PlanarConfiguration == 1
           && metadata.BitsPerSample is 8 or 16
           && metadata.PixelType == $"uint{metadata.BitsPerSample}"
           && ((metadata.BandCount == 1 && metadata.PhotometricInterpretation is 0 or 1)
               || (metadata.BandCount == 3 && metadata.PhotometricInterpretation == 2));

    // 8-bit samples are display values already; deeper samples are stretched over their valid range.
    private static bool DrawsSamplesUnchanged(CogMetadata metadata)
        => metadata.BitsPerSample == 8;

    // The grey a sample gets in a tile whose valid samples span the given range.
    public static byte ToDisplayGrey(CogMetadata metadata, double sample, (double Low, double High) range)
    {
        var low = NormalizeSample((int)Math.Round(range.Low), metadata);
        var high = NormalizeSample((int)Math.Round(range.High), metadata);
        var display = DrawsSamplesUnchanged(metadata)
            ? new DisplayRange(0, byte.MaxValue)
            : new DisplayRange(Math.Min(low, high), Math.Max(low, high));
        return display.ToByte(NormalizeSample((int)Math.Round(sample), metadata));
    }

    public static byte[]? EncodePng(byte[] samples, CogMetadata metadata)
    {
        if (!CanEncodeDisplaySamples(metadata))
        {
            return null;
        }

        ValidateSampleLength(samples.Length, metadata);
        var noData = ParseDisplayNoData(metadata);
        if (noData.IsInvalid)
        {
            return null;
        }

        if (metadata.BitsPerSample == 16)
        {
            var rgba = DecodeToRgba8888(samples, metadata);
            return rgba is null ? null : PngEncoder.Encode(rgba, metadata.TileWidth, metadata.TileHeight);
        }

        var transparency = BuildPngTransparencyChunk(noData.Value, metadata);
        var pngSamples = BuildPngSampleBuffer(samples, metadata);
        return PngEncoder.EncodeSamples(pngSamples, metadata.TileWidth, metadata.TileHeight,
            metadata.BandCount, metadata.BitsPerSample, transparency);
    }

    // Converts decoded chunky COG samples directly into an unpremultiplied RGBA8888 buffer for
    // compositing without an intermediate PNG encode/decode cycle.
    public static byte[]? DecodeToRgba8888(ReadOnlySpan<byte> samples, CogMetadata metadata)
    {
        if (!CanEncodeDisplaySamples(metadata) || !HasValidSampleLength(samples.Length, metadata))
        {
            return null;
        }

        var noData = ParseDisplayNoData(metadata);
        if (noData.IsInvalid)
        {
            return null;
        }

        return WriteRgba(samples, metadata, noData.Value);
    }

    // A warped tile already knows which pixels are valid, so its mask replaces the nodata comparison.
    public static byte[]? DecodeToRgba8888(ReadOnlySpan<byte> samples, CogMetadata metadata, ReadOnlySpan<byte> validityMask)
    {
        if (!CanEncodeDisplaySamples(metadata) || !HasValidSampleLength(samples.Length, metadata)
            || validityMask.Length != metadata.TileWidth * metadata.TileHeight)
        {
            return null;
        }

        var stride = metadata.BandCount * (metadata.BitsPerSample / 8);
        var rgba = new byte[checked(validityMask.Length * 4)];
        var context = new RgbaDecodeContext
        {
            Metadata = metadata,
            Range = ResolveDisplayRange(samples, metadata, validityMask),
        };
        for (var i = 0; i < validityMask.Length; i++)
        {
            if (validityMask[i] != 0)
            {
                WriteRgbaPixel(samples.Slice(i * stride, stride), rgba.AsSpan(i * 4, 4), context);
            }
        }

        return rgba;
    }

    private static byte[] WriteRgba(ReadOnlySpan<byte> samples, CogMetadata metadata, int? noData)
    {
        var pixelCount = checked(metadata.TileWidth * metadata.TileHeight);
        var rgba = new byte[checked(pixelCount * 4)];
        var stride = metadata.BandCount * (metadata.BitsPerSample / 8);
        var context = new RgbaDecodeContext
        {
            Metadata = metadata,
            NoData = noData,
            Range = ResolveDisplayRange(samples, metadata, noData),
        };
        for (var i = 0; i < pixelCount; i++)
        {
            WriteRgbaPixel(samples.Slice(i * stride, stride), rgba.AsSpan(i * 4, 4), context);
        }

        return rgba;
    }

    // Keeping only the high byte of a 16-bit sample renders typical elevation or reflectance values
    // (0 to a few thousand) near black, so 16-bit tiles stretch over their own valid sample range.
    // Bands share one range so RGB keeps its colour balance. 8-bit samples pass through unchanged.
    private static DisplayRange ResolveDisplayRange(ReadOnlySpan<byte> samples, CogMetadata metadata, int? noData)
    {
        if (DrawsSamplesUnchanged(metadata))
        {
            return new DisplayRange(0, byte.MaxValue);
        }

        var range = DisplayRange.Empty;
        var stride = metadata.BandCount * 2;
        for (var offset = 0; offset < samples.Length; offset += stride)
        {
            var pixel = samples.Slice(offset, stride);
            if (!IsNoDataPixel(pixel, metadata, noData))
            {
                range = ExtendRange(range, pixel, metadata);
            }
        }

        return range.OrZero();
    }

    private static DisplayRange ResolveDisplayRange(ReadOnlySpan<byte> samples, CogMetadata metadata, ReadOnlySpan<byte> validityMask)
    {
        if (metadata.BitsPerSample == 8)
        {
            return new DisplayRange(0, byte.MaxValue);
        }

        var range = DisplayRange.Empty;
        var stride = metadata.BandCount * 2;
        for (var i = 0; i < validityMask.Length; i++)
        {
            if (validityMask[i] != 0)
            {
                range = ExtendRange(range, samples.Slice(i * stride, stride), metadata);
            }
        }

        return range.OrZero();
    }

    private static DisplayRange ExtendRange(DisplayRange range, ReadOnlySpan<byte> pixel, CogMetadata metadata)
    {
        for (var band = 0; band < metadata.BandCount; band++)
        {
            var value = NormalizeSample(ReadUnsignedSample(pixel, band * 2, metadata), metadata);
            range = new DisplayRange(Math.Min(range.Minimum, value), Math.Max(range.Maximum, value));
        }

        return range;
    }

    private static bool IsNoDataPixel(ReadOnlySpan<byte> pixel, CogMetadata metadata, int? noData)
    {
        if (noData is not { } code)
        {
            return false;
        }

        var bytesPerSample = metadata.BitsPerSample / 8;
        for (var band = 0; band < metadata.BandCount; band++)
        {
            if (ReadUnsignedSample(pixel, band * bytesPerSample, metadata) != code)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasValidSampleLength(int sampleLength, CogMetadata metadata)
    {
        if (metadata.TileWidth <= 0 || metadata.TileHeight <= 0)
        {
            return false;
        }

        var expected = checked((long)metadata.TileWidth * metadata.TileHeight * metadata.BandCount * (metadata.BitsPerSample / 8));
        return expected <= TileDecompressor.DefaultMaxDecompressedBytes && sampleLength == expected;
    }

    private static void ValidateSampleLength(int sampleLength, CogMetadata metadata)
    {
        if (!HasValidSampleLength(sampleLength, metadata))
        {
            throw new InvalidDataException("Decoded COG tile length does not match its pixel layout.");
        }
    }

    private static ParsedNoData ParseDisplayNoData(CogMetadata metadata)
    {
        if (metadata.NoData is null)
        {
            return new ParsedNoData { Value = null };
        }

        var maximum = SampleMaximum(metadata.BitsPerSample);
        if (!double.TryParse(metadata.NoData, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value) || value < 0 || value > maximum
            || BitConverter.DoubleToInt64Bits(value + 0d) != BitConverter.DoubleToInt64Bits(Math.Truncate(value) + 0d))
        {
            return new ParsedNoData { IsInvalid = true };
        }

        return new ParsedNoData { Value = (int)value };
    }

    private static byte[]? BuildPngTransparencyChunk(int? noData, CogMetadata metadata)
    {
        if (noData is not { } code)
        {
            return null;
        }

        var encoded = (ushort)NormalizeSample(code, metadata);
        var transparency = new byte[metadata.BandCount * 2];
        for (var band = 0; band < metadata.BandCount; band++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(transparency.AsSpan(band * 2), encoded);
        }

        return transparency;
    }

    private static byte[] BuildPngSampleBuffer(ReadOnlySpan<byte> samples, CogMetadata metadata)
    {
        var pngSamples = new byte[samples.Length];
        for (var offset = 0; offset < samples.Length; offset++)
        {
            pngSamples[offset] = (byte)NormalizeSample(samples[offset], metadata);
        }

        return pngSamples;
    }

    private static void WriteRgbaPixel(ReadOnlySpan<byte> src, Span<byte> dst, RgbaDecodeContext context)
    {
        var metadata = context.Metadata;
        if (metadata.BandCount == 1)
        {
            var raw = ReadUnsignedSample(src, 0, metadata);
            if (context.NoData == raw)
            {
                dst.Clear();
                return;
            }

            var gray = context.Range.ToByte(NormalizeSample(raw, metadata));
            dst[0] = gray;
            dst[1] = gray;
            dst[2] = gray;
            dst[3] = 255;
            return;
        }

        var bytesPerSample = metadata.BitsPerSample / 8;
        var r = ReadUnsignedSample(src, 0, metadata);
        var g = ReadUnsignedSample(src, bytesPerSample, metadata);
        var b = ReadUnsignedSample(src, bytesPerSample * 2, metadata);
        if (context.NoData is { } code && r == code && g == code && b == code)
        {
            dst.Clear();
            return;
        }

        dst[0] = context.Range.ToByte(r);
        dst[1] = context.Range.ToByte(g);
        dst[2] = context.Range.ToByte(b);
        dst[3] = 255;
    }

    private static int ReadUnsignedSample(ReadOnlySpan<byte> src, int offset, CogMetadata metadata)
        => metadata.BitsPerSample == 8
            ? src[offset]
            : metadata.IsLittleEndian
                ? BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(offset))
                : BinaryPrimitives.ReadUInt16BigEndian(src.Slice(offset));

    public static int NormalizeSample(int value, CogMetadata metadata)
        => metadata.PhotometricInterpretation == 0 ? SampleMaximum(metadata.BitsPerSample) - value : value;

    private static int SampleMaximum(int bitsPerSample)
        => bitsPerSample == 8 ? byte.MaxValue : ushort.MaxValue;


    private readonly record struct ParsedNoData
    {
        public int? Value { get; init; }

        public bool IsInvalid { get; init; }
    }

    private readonly record struct RgbaDecodeContext
    {
        public required CogMetadata Metadata { get; init; }

        public int? NoData { get; init; }

        public required DisplayRange Range { get; init; }
    }

    private readonly record struct DisplayRange(int Minimum, int Maximum)
    {
        public static DisplayRange Empty => new(int.MaxValue, int.MinValue);

        public DisplayRange OrZero() => Minimum > Maximum ? new DisplayRange(0, 0) : this;

        public byte ToByte(int value)
        {
            if (Maximum <= Minimum)
            {
                return value > 0 ? byte.MaxValue : byte.MinValue;
            }

            var span = Maximum - Minimum;
            var clamped = Math.Clamp(value, Minimum, Maximum) - Minimum;
            return (byte)(((long)clamped * byte.MaxValue + span / 2) / span);
        }
    }
}
