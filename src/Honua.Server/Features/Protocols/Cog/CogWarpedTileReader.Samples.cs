// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogWarpedTileReader
{
    internal static byte[]? EncodeBlockPng(RasterBlock block)
        => EncodeBlockPng(block, metadata: null);

    internal static byte[]? EncodeBlockPng(RasterBlock block, CogMetadata? metadata)
    {
        var pixelCount = block.Width * block.Height;
        if (block.Bands.Count is not (1 or 3) || block.Mask.Length < pixelCount)
        {
            return null;
        }

        var rgba = new byte[pixelCount * 4];
        var scale = block.SourceSampleType == RasterSampleType.Unsigned16 ? 255.0 / 65535.0 : 1.0;
        var invertGray = block.Bands.Count == 1
            && metadata is { PhotometricInterpretation: 0 }
            && block.SourceSampleType is RasterSampleType.Unsigned8 or RasterSampleType.Unsigned16;
        for (var i = 0; i < pixelCount; i++)
        {
            var rRaw = invertGray ? NormalizeGrayscale(block.Bands[0][i], block.SourceSampleType, metadata!) : block.Bands[0][i];
            var r = ToByte(rRaw * scale);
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

    private static double NormalizeGrayscale(double value, RasterSampleType sampleType, CogMetadata metadata)
    {
        if (!double.IsFinite(value))
        {
            return value;
        }

        var bits = sampleType == RasterSampleType.Unsigned16 ? 16 : 8;
        var max = bits == 16 ? ushort.MaxValue : byte.MaxValue;
        var normalized = CogTileEncoder.NormalizeSample((int)Math.Clamp(Math.Round(value), 0, max), metadata with { BitsPerSample = bits });
        return normalized;
    }

    private static TileBounds ExpandBounds(TileBounds bounds, int tileSize, int bufferPixels)
    {
        if (bufferPixels <= 0)
        {
            return bounds;
        }

        var stepX = (bounds.XMax - bounds.XMin) / tileSize;
        var stepY = (bounds.YMax - bounds.YMin) / tileSize;
        return new TileBounds(
            bounds.XMin - (bufferPixels * stepX),
            bounds.YMin - (bufferPixels * stepY),
            bounds.XMax + (bufferPixels * stepX),
            bounds.YMax + (bufferPixels * stepY));
    }

    private static void ValidateRequestedBands(IReadOnlyList<int>? bandIndexes, int bandCount)
    {
        if (bandIndexes is null)
        {
            return;
        }

        foreach (var band in bandIndexes)
        {
            if (band < 1 || band > bandCount)
            {
                throw new ArgumentException($"Requested band index {band} is outside the source band count ({bandCount}).", nameof(bandIndexes));
            }
        }
    }

    private static RasterWorkEstimate BuildWorkEstimate(
        PreparedWarpRead prepared,
        ByteRange[] ranges,
        int coalescedCount)
    {
        var outputSize = prepared.Request.TileSize + (2 * prepared.Request.BufferPixels);
        long compressedBytes = 0;
        for (var i = 0; i < ranges.Length; i++)
        {
            compressedBytes += ranges[i].Length;
        }

        return RasterWorkEstimators.ForWarpedCogTile(new WarpedCogWorkInput
        {
            Metadata = prepared.Metadata,
            CompressedRangeBytes = compressedBytes,
            TileCount = ranges.Length,
            RangeCount = coalescedCount,
            OutputWidth = outputSize,
            OutputHeight = outputSize,
        });
    }

    private static AssembledPlanes? CreateClippedPlanes(WarpReadContext context, IReadOnlyList<SourceTileCoord> tiles)
    {
        var minCol = tiles.Min(t => t.Col);
        var minRow = tiles.Min(t => t.Row);
        var originX = minCol * context.Metadata.TileWidth;
        var originY = minRow * context.Metadata.TileHeight;
        var rawWidth = (tiles.Max(t => t.Col) - minCol + 1) * context.Metadata.TileWidth;
        var rawHeight = (tiles.Max(t => t.Row) - minRow + 1) * context.Metadata.TileHeight;
        var width = Math.Min(rawWidth, Math.Max(0, context.Overview.Width - originX));
        var height = Math.Min(rawHeight, Math.Max(0, context.Overview.Height - originY));
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var bands = Enumerable.Range(0, context.Metadata.BandCount).Select(_ => new double[width * height]).ToList();
        return new AssembledPlanes { OriginX = originX, OriginY = originY, Width = width, Height = height, Bands = bands };
    }

    private static bool CopyTileIntoBands(
        CogMetadata metadata,
        CogOverviewLevel overview,
        (byte[] RawTile, SourceTileCoord Coord, AssembledPlanes Assembled) target)
    {
        var sourceBytes = metadata.Compression == "JPEG"
            ? JpegTileAssembler.Assemble(target.RawTile, overview.JpegTables, metadata)
            : target.RawTile;
        if (sourceBytes is null)
        {
            return false;
        }

        var predictor = overview.Predictor > 0 ? overview.Predictor : metadata.Predictor;
        var layout = new TilePixelLayout(metadata.TileWidth, metadata.BandCount, metadata.BitsPerSample, predictor, metadata.IsLittleEndian);
        var (decoded, contentType) = TileDecompressor.Decompress(sourceBytes, metadata.Compression, layout);
        if (contentType == "image/jpeg")
        {
            if (CogTileDecoder.TryDecodeJpegForRender(decoded, contentType, metadata) is not { } jpeg)
            {
                return false;
            }

            (decoded, metadata) = jpeg;
        }

        CopyDecodedSamples(metadata, decoded, (target.Coord, target.Assembled));
        return true;
    }

    private static void CopyDecodedSamples(
        CogMetadata metadata,
        byte[] decoded,
        (SourceTileCoord Coord, AssembledPlanes Assembled) target)
    {
        var bytesPerSample = Math.Max(1, metadata.BitsPerSample / 8);
        var dstX0 = (target.Coord.Col * metadata.TileWidth) - target.Assembled.OriginX;
        var dstY0 = (target.Coord.Row * metadata.TileHeight) - target.Assembled.OriginY;
        var validWidth = Math.Min(metadata.TileWidth, target.Assembled.Width - dstX0);
        var validHeight = Math.Min(metadata.TileHeight, target.Assembled.Height - dstY0);
        var bandCount = Math.Min(metadata.BandCount, target.Assembled.Bands.Count);
        for (var y = 0; y < validHeight; y++)
        {
            for (var x = 0; x < validWidth; x++)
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

    private static RasterBlock? BuildRasterBlock(
        PreparedWarpRead prepared,
        AssembledPlanes assembled,
        SampleCoordinateGrid sampleGrid)
    {
        var selectedBands = ResolveSelectedBands(prepared.Request.BandIndexes, assembled.Bands.Count);
        if (selectedBands is null)
        {
            return null;
        }

        var noData = prepared.Request.NoDataOverride ?? ParseNoData(prepared.Metadata.NoData);
        var (resampledBands, mask) = ResampleSelectedBands(
            (prepared.Request.Resampling, selectedBands, noData),
            assembled,
            ShiftSampleGrid(sampleGrid, assembled));
        return new RasterBlock
        {
            Width = sampleGrid.OutputWidth,
            Height = sampleGrid.OutputHeight,
            Bands = resampledBands,
            Mask = mask,
            SourceSampleType = MapSampleType(prepared.Metadata),
            BandNames = selectedBands.Select(static i => (string?)$"b{i + 1}").ToArray(),
            NoData = noData,
        };
    }

    private static SampleCoordinateGrid ShiftSampleGrid(SampleCoordinateGrid sampleGrid, AssembledPlanes assembled) => new()
    {
        OutputWidth = sampleGrid.OutputWidth,
        OutputHeight = sampleGrid.OutputHeight,
        SourceX = sampleGrid.SourceX.Select(x => x - assembled.OriginX).ToArray(),
        SourceY = sampleGrid.SourceY.Select(y => y - assembled.OriginY).ToArray(),
    };

    private static (List<double[]> Bands, byte[] Mask) ResampleSelectedBands(
        (Honua.Core.Features.Rasters.Warp.RasterResampling Resampling, int[] SelectedBands, double? NoData) options,
        AssembledPlanes assembled,
        SampleCoordinateGrid shifted)
    {
        var validityMask = BuildSharedValidityMask(assembled, options.SelectedBands, options.NoData);
        var resampledBands = new List<double[]>(options.SelectedBands.Length);
        byte[]? mask = null;
        foreach (var b in options.SelectedBands)
        {
            var plane = new SourceRasterPlane { Width = assembled.Width, Height = assembled.Height, Samples = assembled.Bands[b], ValidityMask = validityMask };
            var resampled = RasterWarpResampler.ResamplePlane(plane, shifted, options.Resampling);
            ApplyNoDataFallback(resampled.Values, resampled.Mask, options.NoData);
            resampledBands.Add(resampled.Values);
            mask ??= resampled.Mask;
        }

        return (resampledBands, mask ?? []);
    }

    private static int[]? ResolveSelectedBands(IReadOnlyList<int>? indexes, int bandCount)
    {
        if (indexes is not { Count: > 0 })
        {
            return Enumerable.Range(0, bandCount).ToArray();
        }

        var selected = new int[indexes.Count];
        for (var i = 0; i < indexes.Count; i++)
        {
            if (indexes[i] < 1 || indexes[i] > bandCount)
            {
                return null;
            }

            selected[i] = indexes[i] - 1;
        }

        return selected;
    }

    private static byte[] BuildSharedValidityMask(AssembledPlanes assembled, int[] selectedBands, double? noData)
    {
        var count = assembled.Width * assembled.Height;
        var mask = new byte[count];
        for (var i = 0; i < count; i++)
        {
            if (HasInvalidSelectedSample(assembled.Bands, selectedBands, i)
                || IsAllBandsNoData(assembled.Bands, i, noData))
            {
                continue;
            }

            mask[i] = byte.MaxValue;
        }

        return mask;
    }

    private static bool HasInvalidSelectedSample(List<double[]> bands, int[] selectedBands, int index)
    {
        for (var i = 0; i < selectedBands.Length; i++)
        {
            if (double.IsNaN(bands[selectedBands[i]][index]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAllBandsNoData(List<double[]> bands, int index, double? noData)
    {
        if (noData is not { } code)
        {
            return false;
        }

        for (var b = 0; b < bands.Count; b++)
        {
            if (bands[b][index].CompareTo(code) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void ApplyNoDataFallback(double[] values, byte[] mask, double? noData)
    {
        if (noData is not { } code)
        {
            return;
        }

        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0)
            {
                values[i] = code;
            }
        }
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
        ("int16", _) => RasterSampleType.Signed16,
        ("uint16", _) => RasterSampleType.Unsigned16,
        ("int32", _) => RasterSampleType.Signed32,
        ("uint32", _) => RasterSampleType.Unsigned32,
        ("float32", _) => RasterSampleType.Floating32,
        ("float64", _) => RasterSampleType.Floating64,
        (_, 16) => RasterSampleType.Unsigned16,
        (_, 32) => RasterSampleType.Floating32,
        (_, 64) => RasterSampleType.Floating64,
        _ => RasterSampleType.Unsigned8,
    };

    private static double? ParseNoData(string? raw)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static byte ToByte(double value) => double.IsFinite(value) ? (byte)Math.Clamp(Math.Round(value), 0, 255) : (byte)0;
}

internal sealed record WarpedTileReadRequest
{
    public required CogRegistration Registration { get; init; }
    public required RasterWindowRequest Request { get; init; }
    public Func<RasterWorkEstimate, CancellationToken, ValueTask<RasterAdmissionDecision?>>? AdmitAsync { get; init; }
}

internal sealed record WarpedTileReadResult
{
    public RasterBlock? Block { get; init; }
    public RasterAdmissionDecision? AdmissionDenial { get; init; }
    public string? BudgetExceededMessage { get; init; }
}
