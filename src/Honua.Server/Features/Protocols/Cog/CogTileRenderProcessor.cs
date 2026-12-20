// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed record CogTileRenderResult(byte[] Samples, CogMetadata Metadata);

internal static class CogTileRenderProcessor
{
    private static readonly HashSet<string> NonRenderQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "async",
    };

    public static RasterRenderSpecBindResult BindQuery(IQueryCollection query)
    {
        var filtered = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query)
        {
            if (NonRenderQueryKeys.Contains(pair.Key))
            {
                continue;
            }

            var values = new string[pair.Value.Count];
            for (var i = 0; i < pair.Value.Count; i++)
            {
                values[i] = pair.Value[i] ?? string.Empty;
            }

            filtered[pair.Key] = values;
        }

        return RasterRenderSpecQueryBinder.TryBind(filtered);
    }

    public static CogTileRenderResult? Apply(
        CogMetadata metadata,
        byte[] samples,
        RasterRenderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(spec);

        if (spec.IsDefault)
        {
            return new CogTileRenderResult(samples, metadata);
        }

        var bytesPerSample = metadata.BitsPerSample / 8;
        if (bytesPerSample is not (1 or 2 or 4) || metadata.BandCount <= 0)
        {
            return null;
        }

        var pixelCount = metadata.TileWidth * metadata.TileHeight;
        var expectedBytes = pixelCount * metadata.BandCount * bytesPerSample;
        if (samples.Length < expectedBytes)
        {
            return null;
        }

        return spec.Expression is { } expression
            ? ApplyExpression(new SampleBuffer(samples, metadata, bytesPerSample), expression, spec.Rescale)
            : ApplyBandSelection(new SampleBuffer(samples, metadata, bytesPerSample), spec);
    }

    private static CogTileRenderResult? ApplyExpression(
        SampleBuffer buffer,
        RasterExpression expression,
        IReadOnlyList<RasterRescaleRange>? rescale)
    {
        var outBands = expression.Outputs.Count;
        if (outBands is <= 0 or > RasterRenderSpec.MaxBands)
        {
            return null;
        }

        var pixelCount = buffer.Metadata.TileWidth * buffer.Metadata.TileHeight;
        var output = new byte[pixelCount * outBands];
        for (var pixel = 0; pixel < pixelCount; pixel++)
        {
            var currentPixel = pixel;
            var values = RasterExpressionEvaluator.EvaluatePixel(
                expression,
                (_, band) => ReadBandValue(buffer, currentPixel, band));
            WriteScaledPixel(output, (pixel * outBands, values), rescale);
        }

        return new CogTileRenderResult(output, ToByteMetadata(buffer.Metadata, outBands));
    }

    private static CogTileRenderResult? ApplyBandSelection(SampleBuffer buffer, RasterRenderSpec spec)
    {
        var selected = spec.Bands is { Count: > 0 } bands
            ? bands
            : Enumerable.Range(1, buffer.Metadata.BandCount).ToArray();
        if (selected.Any(band => band < 1 || band > buffer.Metadata.BandCount))
        {
            return null;
        }

        var pixelCount = buffer.Metadata.TileWidth * buffer.Metadata.TileHeight;
        var output = new byte[pixelCount * selected.Count];
        var values = new double[selected.Count];
        for (var pixel = 0; pixel < pixelCount; pixel++)
        {
            for (var b = 0; b < selected.Count; b++)
            {
                values[b] = ReadBandValue(buffer, pixel, selected[b]);
            }

            WriteScaledPixel(output, (pixel * selected.Count, values), spec.Rescale);
        }

        return new CogTileRenderResult(output, ToByteMetadata(buffer.Metadata, selected.Count));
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

    private static void WriteScaledPixel(
        byte[] output,
        (int Offset, double[] Values) target,
        IReadOnlyList<RasterRescaleRange>? rescale)
    {
        for (var i = 0; i < target.Values.Length; i++)
        {
            var value = target.Values[i];
            if (!double.IsFinite(value))
            {
                output[target.Offset + i] = 0;
                continue;
            }

            if (rescale is { Count: > 0 })
            {
                var range = rescale[Math.Min(i, rescale.Count - 1)];
                var span = range.Max - range.Min;
                value = Math.Abs(span) < double.Epsilon ? 0.0 : ((value - range.Min) / span) * 255.0;
            }

            output[target.Offset + i] = (byte)Math.Clamp(Math.Round(value), 0, 255);
        }
    }

    private static CogMetadata ToByteMetadata(CogMetadata source, int bandCount) => source with
    {
        BandCount = bandCount,
        BitsPerSample = 8,
        PixelType = "uint8",
        Predictor = 1,
        PhotometricInterpretation = bandCount >= 3 ? 2 : 1,
    };

    private readonly record struct SampleBuffer(byte[] Samples, CogMetadata Metadata, int BytesPerSample);
}
