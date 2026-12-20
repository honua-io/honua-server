// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public sealed record RasterSampleRenderResult(byte[] Samples, CogMetadata Metadata);

public static class RasterSampleRenderPipeline
{
    public static RasterSampleRenderResult? Apply(
        CogMetadata metadata,
        byte[] samples,
        RasterRenderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(spec);

        if (spec.IsDefault)
        {
            return new RasterSampleRenderResult(samples, metadata);
        }

        var bytesPerSample = metadata.BitsPerSample / 8;
        if (bytesPerSample is not (1 or 2 or 4)
            || metadata.BandCount <= 0
            || metadata.TileWidth <= 0
            || metadata.TileHeight <= 0)
        {
            return null;
        }

        var expectedBytes = (long)metadata.TileWidth * metadata.TileHeight * metadata.BandCount * bytesPerSample;
        if (samples.Length < expectedBytes)
        {
            return null;
        }

        var buffer = new SampleBuffer
        {
            Samples = samples,
            Metadata = metadata,
            BytesPerSample = bytesPerSample,
            SourceNoData = ParseSourceNoData(metadata.NoData),
        };
        return spec.Expression is { } expression
            ? ApplyExpression(buffer, expression, spec.Rescale)
            : ApplyBandSelection(buffer, spec);
    }

    private static RasterSampleRenderResult? ApplyExpression(
        SampleBuffer buffer,
        RasterExpression expression,
        IReadOnlyList<RasterRescaleRange>? rescale)
    {
        var outBands = expression.Outputs.Count;
        if (outBands is <= 0 or > RasterRenderSpec.MaxBands)
        {
            return null;
        }

        return ExecuteWithNoDataFallback(
            buffer,
            new OutputSpec { Rescale = rescale, NoDataMode = NoDataMode.None, OutBands = outBands },
            pixel => RasterExpressionEvaluator.EvaluatePixel(expression, (_, band) => ReadBandValue(buffer, pixel, band)));
    }

    private static RasterSampleRenderResult? ApplyBandSelection(SampleBuffer buffer, RasterRenderSpec spec)
    {
        var selected = spec.Bands is { Count: > 0 } bands
            ? bands
            : Enumerable.Range(1, buffer.Metadata.BandCount).ToArray();
        if (selected.Any(band => band < 1 || band > buffer.Metadata.BandCount))
        {
            return null;
        }

        if (spec.Rescale is not { Count: > 0 })
        {
            return ApplyRawBandSelection(buffer, selected);
        }

        var values = new double[selected.Count];
        return ExecuteWithNoDataFallback(
            buffer,
            new OutputSpec { Rescale = spec.Rescale, NoDataMode = NoDataMode.None, OutBands = selected.Count },
            pixel =>
            {
                FillSelectedValues(buffer, pixel, (selected, values));
                return values;
            });
    }

    private static RasterSampleRenderResult ExecuteWithNoDataFallback(
        SampleBuffer buffer,
        OutputSpec spec,
        Func<int, double[]> evaluatePixel)
    {
        var initialMode = buffer.SourceNoData is not null ? NoDataMode.ReserveZero : NoDataMode.None;
        var pass = RenderPass(buffer, spec with { NoDataMode = initialMode }, evaluatePixel);
        if (initialMode == NoDataMode.None && pass.InvalidSamples == InvalidSampleOutcome.Encountered)
        {
            pass = RenderPass(buffer, spec with { NoDataMode = NoDataMode.ReserveZero }, evaluatePixel);
        }

        return new RasterSampleRenderResult(pass.Output, ToByteMetadata(buffer.Metadata, spec.OutBands, pass.Mode));
    }

    private static RenderPassResult RenderPass(
        SampleBuffer buffer,
        OutputSpec spec,
        Func<int, double[]> evaluatePixel)
    {
        var pixelCount = buffer.Metadata.TileWidth * buffer.Metadata.TileHeight;
        var output = new byte[pixelCount * spec.OutBands];
        var invalidSamples = spec.NoDataMode == NoDataMode.ReserveZero
            ? InvalidSampleOutcome.Encountered
            : InvalidSampleOutcome.None;

        for (var pixel = 0; pixel < pixelCount; pixel++)
        {
            var offset = pixel * spec.OutBands;
            if (IsSourceNoDataPixel(buffer, pixel))
            {
                invalidSamples = InvalidSampleOutcome.Encountered;
                Array.Clear(output, offset, spec.OutBands);
                continue;
            }

            var values = evaluatePixel(pixel);
            if (spec.NoDataMode == NoDataMode.None && HasNonFiniteValue(values))
            {
                return new RenderPassResult(output, NoDataMode.None, InvalidSampleOutcome.Encountered);
            }

            if (HasNonFiniteValue(values))
            {
                invalidSamples = InvalidSampleOutcome.Encountered;
                Array.Clear(output, offset, spec.OutBands);
                continue;
            }

            WriteScaledPixel(output, new PixelTarget(offset, values), spec);
        }

        return new RenderPassResult(output, spec.NoDataMode, invalidSamples);
    }

    private static RasterSampleRenderResult ApplyRawBandSelection(
        SampleBuffer buffer,
        IReadOnlyList<int> selected)
    {
        var pixelCount = buffer.Metadata.TileWidth * buffer.Metadata.TileHeight;
        var srcStride = buffer.Metadata.BandCount * buffer.BytesPerSample;
        var dstStride = selected.Count * buffer.BytesPerSample;
        var output = new byte[pixelCount * dstStride];

        for (var pixel = 0; pixel < pixelCount; pixel++)
        {
            var srcPixelOffset = pixel * srcStride;
            var dstPixelOffset = pixel * dstStride;
            for (var band = 0; band < selected.Count; band++)
            {
                var srcOffset = srcPixelOffset + ((selected[band] - 1) * buffer.BytesPerSample);
                var dstOffset = dstPixelOffset + (band * buffer.BytesPerSample);
                Buffer.BlockCopy(buffer.Samples, srcOffset, output, dstOffset, buffer.BytesPerSample);
            }
        }

        var photometric = selected.Count >= 3
            ? 2
            : buffer.Metadata.BandCount == 1
                ? buffer.Metadata.PhotometricInterpretation
                : 1;
        var metadata = buffer.Metadata with
        {
            BandCount = selected.Count,
            Predictor = 1,
            PhotometricInterpretation = photometric,
        };
        return new RasterSampleRenderResult(output, metadata);
    }

    private static void FillSelectedValues(
        SampleBuffer buffer,
        int pixel,
        (IReadOnlyList<int> Selected, double[] Values) target)
    {
        for (var b = 0; b < target.Selected.Count; b++)
        {
            target.Values[b] = ReadBandValue(buffer, pixel, target.Selected[b]);
        }
    }

    private static bool IsSourceNoDataPixel(SampleBuffer buffer, int pixelIndex)
    {
        if (buffer.SourceNoData is not { } noData)
        {
            return false;
        }

        var noDataBits = BitConverter.DoubleToInt64Bits(noData + 0d);
        for (var band = 1; band <= buffer.Metadata.BandCount; band++)
        {
            var value = ReadBandValue(buffer, pixelIndex, band);
            if (BitConverter.DoubleToInt64Bits(value + 0d) != noDataBits)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasNonFiniteValue(double[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (!double.IsFinite(values[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static double? ParseSourceNoData(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed)
            ? parsed
            : null;
    }

    private static double ReadBandValue(SampleBuffer buffer, int pixelIndex, int oneBasedBand)
    {
        if (oneBasedBand < 1 || oneBasedBand > buffer.Metadata.BandCount)
        {
            return double.NaN;
        }

        var sampleIndex = ((pixelIndex * buffer.Metadata.BandCount) + (oneBasedBand - 1)) * buffer.BytesPerSample;
        var span = buffer.Samples.AsSpan(sampleIndex, buffer.BytesPerSample);
        var isFloat = buffer.Metadata.PixelType.StartsWith("float", StringComparison.OrdinalIgnoreCase);
        var isSigned = buffer.Metadata.PixelType.StartsWith("int", StringComparison.OrdinalIgnoreCase);
        return buffer.BytesPerSample switch
        {
            1 => isSigned ? (sbyte)span[0] : span[0],
            2 => ReadTwoByteSample(span, buffer.Metadata),
            4 when isFloat => buffer.Metadata.IsLittleEndian
                ? BinaryPrimitives.ReadSingleLittleEndian(span)
                : BinaryPrimitives.ReadSingleBigEndian(span),
            4 => ReadFourByteInteger(span, buffer.Metadata),
            _ => double.NaN,
        };
    }

    private static double ReadTwoByteSample(ReadOnlySpan<byte> span, CogMetadata metadata)
    {
        if (metadata.PixelType.StartsWith("int", StringComparison.OrdinalIgnoreCase))
        {
            return metadata.IsLittleEndian
                ? BinaryPrimitives.ReadInt16LittleEndian(span)
                : BinaryPrimitives.ReadInt16BigEndian(span);
        }

        return metadata.IsLittleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(span)
            : BinaryPrimitives.ReadUInt16BigEndian(span);
    }

    private static double ReadFourByteInteger(ReadOnlySpan<byte> span, CogMetadata metadata)
    {
        if (metadata.PixelType.StartsWith("int", StringComparison.OrdinalIgnoreCase))
        {
            return metadata.IsLittleEndian
                ? BinaryPrimitives.ReadInt32LittleEndian(span)
                : BinaryPrimitives.ReadInt32BigEndian(span);
        }

        return metadata.IsLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(span)
            : BinaryPrimitives.ReadUInt32BigEndian(span);
    }

    private static void WriteScaledPixel(byte[] output, PixelTarget target, OutputSpec spec)
    {
        var minOutput = spec.NoDataMode == NoDataMode.ReserveZero ? 1.0 : 0.0;
        var rangeSpan = 255.0 - minOutput;
        for (var i = 0; i < target.Values.Length; i++)
        {
            var value = target.Values[i];
            if (spec.Rescale is { Count: > 0 } rescale)
            {
                var range = rescale[Math.Min(i, rescale.Count - 1)];
                var span = range.Max - range.Min;
                value = Math.Abs(span) < double.Epsilon
                    ? minOutput
                    : minOutput + (((value - range.Min) / span) * rangeSpan);
            }

            output[target.Offset + i] = (byte)Math.Clamp(Math.Round(value), minOutput, 255.0);
        }
    }

    private static CogMetadata ToByteMetadata(CogMetadata source, int bandCount, NoDataMode noDataMode) => source with
    {
        BandCount = bandCount,
        BitsPerSample = 8,
        PixelType = "uint8",
        Predictor = 1,
        PlanarConfiguration = 1,
        PhotometricInterpretation = bandCount >= 3 ? 2 : 1,
        NoData = noDataMode == NoDataMode.ReserveZero ? "0" : null,
    };

    private enum NoDataMode
    {
        None,
        ReserveZero,
    }

    private readonly record struct OutputSpec
    {
        public IReadOnlyList<RasterRescaleRange>? Rescale { get; init; }

        public required NoDataMode NoDataMode { get; init; }

        public required int OutBands { get; init; }
    }

    private readonly record struct PixelTarget(int Offset, double[] Values);

    private enum InvalidSampleOutcome
    {
        None,
        Encountered,
    }

    private readonly record struct RenderPassResult(byte[] Output, NoDataMode Mode, InvalidSampleOutcome InvalidSamples);

    private readonly record struct SampleBuffer
    {
        public required byte[] Samples { get; init; }

        public required CogMetadata Metadata { get; init; }

        public required int BytesPerSample { get; init; }

        public double? SourceNoData { get; init; }
    }
}
