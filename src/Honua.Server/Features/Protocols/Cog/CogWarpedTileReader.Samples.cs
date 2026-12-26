// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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

    // Samples start as NaN so pixels of tiles the file does not store read as invalid.
    private static AssembledPlanes CreateWindowPlanes(CogMetadata metadata, SourcePixelWindow window)
    {
        var width = (int)(window.MaxX - window.MinX);
        var height = (int)(window.MaxY - window.MinY);
        var bands = new List<double[]>(metadata.BandCount);
        for (var band = 0; band < metadata.BandCount; band++)
        {
            var plane = new double[width * height];
            Array.Fill(plane, double.NaN);
            bands.Add(plane);
        }

        return new AssembledPlanes { OriginX = (int)window.MinX, OriginY = (int)window.MinY, Width = width, Height = height, Bands = bands };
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
        var (decoded, contentType) = TileDecompressor.Decompress(sourceBytes, metadata.Compression, layout, StoredTileBytes(metadata, metadata.BandCount * metadata.BitsPerSample));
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

    // A stored tile never unpacks to more than its own pixels, whatever its compressed stream claims.
    private static int StoredTileBytes(CogMetadata metadata, int bitsPerPixel)
    {
        var rowBytes = (((long)metadata.TileWidth * bitsPerPixel) + 7) / 8;
        return (int)Math.Clamp(rowBytes * metadata.TileHeight, 1, TileDecompressor.DefaultMaxDecompressedBytes);
    }

    // Pixels the mask clears, or that a mask tile missing from the file would describe, become invalid.
    private static void ApplyLevelMask(WarpReadContext context, (byte[] RawTile, SourceTileCoord Coord, AssembledPlanes Assembled) target)
    {
        var (metadata, assembled) = (context.Metadata, target.Assembled);
        var bits = target.RawTile.Length == 0
            ? []
            : TileDecompressor.Decompress(target.RawTile, context.Overview.Mask!.Compression, StoredTileBytes(metadata, 1)).Data;
        var stride = (metadata.TileWidth + 7) / 8;
        var tileOriginX = (target.Coord.Col * metadata.TileWidth) - assembled.OriginX;
        var tileOriginY = (target.Coord.Row * metadata.TileHeight) - assembled.OriginY;
        for (var y = Math.Max(0, -tileOriginY); y < Math.Min(metadata.TileHeight, assembled.Height - tileOriginY); y++)
        {
            for (var x = Math.Max(0, -tileOriginX); x < Math.Min(metadata.TileWidth, assembled.Width - tileOriginX); x++)
            {
                var position = (y * stride) + (x / 8);
                if (position < bits.Length && (bits[position] & (0x80 >> (x % 8))) != 0)
                {
                    continue;
                }

                var index = ((tileOriginY + y) * assembled.Width) + tileOriginX + x;
                assembled.Bands.ForEach(band => band[index] = double.NaN);
            }
        }
    }

    private static void CopyDecodedSamples(
        CogMetadata metadata,
        byte[] decoded,
        (SourceTileCoord Coord, AssembledPlanes Assembled) target)
    {
        var bytesPerSample = Math.Max(1, metadata.BitsPerSample / 8);
        var tileOriginX = (target.Coord.Col * metadata.TileWidth) - target.Assembled.OriginX;
        var tileOriginY = (target.Coord.Row * metadata.TileHeight) - target.Assembled.OriginY;
        var firstX = Math.Max(0, -tileOriginX);
        var firstY = Math.Max(0, -tileOriginY);
        var endX = Math.Min(metadata.TileWidth, target.Assembled.Width - tileOriginX);
        var endY = Math.Min(metadata.TileHeight, target.Assembled.Height - tileOriginY);
        var bandCount = Math.Min(metadata.BandCount, target.Assembled.Bands.Count);
        for (var y = firstY; y < endY; y++)
        {
            for (var x = firstX; x < endX; x++)
            {
                var targetIndex = ((tileOriginY + y) * target.Assembled.Width) + tileOriginX + x;
                for (var b = 0; b < bandCount; b++)
                {
                    var offset = (((y * metadata.TileWidth) + x) * metadata.BandCount + b) * bytesPerSample;
                    target.Assembled.Bands[b][targetIndex] = CogSampleReader.Read(decoded, offset, metadata);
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

        var noData = prepared.Request.NoDataOverride is { } noDataOverride
            ? CogNoData.AtSamplePrecision(prepared.Metadata, noDataOverride)
            : CogNoData.ParseFinite(prepared.Metadata);
        var (resampledBands, mask) = ResampleSelectedBands(
            (prepared.Request, selectedBands, noData),
            assembled,
            ShiftSampleGrid(sampleGrid, assembled));
        return new RasterBlock
        {
            Width = sampleGrid.OutputWidth,
            Height = sampleGrid.OutputHeight,
            Bands = resampledBands,
            Mask = mask,
            SourceSampleType = CogSampleReader.SampleType(prepared.Metadata),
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
        (RasterWindowRequest Request, int[] SelectedBands, double? NoData) options,
        AssembledPlanes assembled,
        SampleCoordinateGrid shifted)
    {
        var validityMask = BuildSharedValidityMask(assembled, options);
        var resampledBands = new List<double[]>(options.SelectedBands.Length);
        byte[]? mask = null;
        foreach (var b in options.SelectedBands)
        {
            var plane = new SourceRasterPlane { Width = assembled.Width, Height = assembled.Height, Samples = assembled.Bands[b], ValidityMask = validityMask };
            var resampled = RasterWarpResampler.ResamplePlane(plane, shifted, options.Request.Resampling);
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

    private static byte[] BuildSharedValidityMask(
        AssembledPlanes assembled,
        (RasterWindowRequest Request, int[] SelectedBands, double? NoData) options)
    {
        var count = assembled.Width * assembled.Height;
        var mask = new byte[count];
        for (var i = 0; i < count; i++)
        {
            if (!HasInvalidSelectedSample(assembled.Bands, options.SelectedBands, i) && !IsMissing(i))
            {
                mask[i] = byte.MaxValue;
            }
        }

        return mask;

        bool IsMissing(int pixel)
        {
            if (options.NoData is not { } code)
            {
                return false;
            }

            return options.Request.RequireEveryBand
                ? Array.Exists(options.SelectedBands, band => CogNoData.Matches(assembled.Bands[band][pixel], code))
                : Array.TrueForAll(options.SelectedBands, band => CogNoData.Matches(assembled.Bands[band][pixel], code));
        }
    }

    private static bool HasInvalidSelectedSample(List<double[]> bands, int[] selectedBands, int index)
    {
        for (var i = 0; i < selectedBands.Length; i++)
        {
            if (!double.IsFinite(bands[selectedBands[i]][index]))
            {
                return true;
            }
        }

        return false;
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
}
