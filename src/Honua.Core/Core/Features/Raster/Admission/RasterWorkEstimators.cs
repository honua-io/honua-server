// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.Admission;

public static class RasterWorkEstimators
{
    private const long CompressedChunkOverheadBytes = 64L * 1024L;
    private const int DefaultRgbaBytesPerPixel = 4;

    public static RasterWorkEstimate ForGridRender(GridRenderWorkInput input)
    {
        var width = Math.Max(1, input.Width);
        var height = Math.Max(1, input.Height);
        var bands = Math.Max(1, input.Bands);
        var bytesPerSample = Math.Max(1, input.BytesPerSample);
        var sources = Math.Max(1, input.Sources);
        var cells = SaturatingMultiply(width, height);
        var bytesPerCell = Math.Max(DefaultRgbaBytesPerPixel, SaturatingMultiply(bands, bytesPerSample));
        var decodedBytes = SaturatingMultiply(cells, bytesPerCell);
        var dbReadBytes = input.IncludesDatabaseRead ? SaturatingMultiply(decodedBytes, sources) : 0L;

        return new RasterWorkEstimate
        {
            Surface = input.Surface,
            Operation = input.Operation,
            OutputCells = cells,
            Sources = sources,
            Bands = bands,
            DecodedBytes = decodedBytes,
            DbReadBytes = dbReadBytes,
            PromotionProcessId = input.PromotionProcessId
        };
    }

    public static int ResolveBytesPerSample(string? pixelType)
    {
        if (string.IsNullOrWhiteSpace(pixelType))
        {
            return 1;
        }

        return pixelType.Trim().ToUpperInvariant() switch
        {
            "1BB" or "2BUI" or "4BUI" or "8BUI" or "8BSI" or "U8" or "S8" or "UINT8" or "INT8" or "BYTE" => 1,
            "16BUI" or "16BSI" or "U16" or "S16" or "UINT16" or "INT16" => 2,
            "32BUI" or "32BSI" or "32BF" or "U32" or "S32" or "F32" or "UINT32" or "INT32" or "FLOAT32" => 4,
            "64BF" or "64BUI" or "64BSI" or "F64" or "U64" or "S64" or "UINT64" or "INT64" or "FLOAT64" or "DOUBLE" => 8,
            _ => 1
        };
    }

    public static RasterWorkEstimate ForZarrSubset(
        ZarrCoverageSubsetPlan plan,
        RasterSurface surface,
        string operation)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var elementBytes = ResolveZarrElementBytes(plan.Array.DataType);
        var cells = ComputeSubsetCells(plan.Request);
        var chunkCount = ComputeChunkCount(plan.Array, plan.Request);
        var chunkDecodedBytes = ComputeChunkDecodedBytes(plan.Array, elementBytes);
        var isCompressed = IsCompressedZarr(plan.Array.Compressor);
        var perChunkReadBytes = isCompressed
            ? SaturatingAdd(chunkDecodedBytes, CompressedChunkOverheadBytes)
            : chunkDecodedBytes;
        var objectRangeBytes = SaturatingMultiply(chunkCount, perChunkReadBytes);
        var decodedBytes = SaturatingMultiply(cells, ResolveZarrElementBytes(plan.Array.ServedDataType));

        return new RasterWorkEstimate
        {
            Surface = surface,
            Operation = operation,
            OutputCells = cells,
            Sources = 1,
            Bands = 1,
            DecodedBytes = decodedBytes,
            ObjectRangeBytes = objectRangeBytes,
            RangeCount = (int)Math.Min(int.MaxValue, chunkCount)
        };
    }

    public static RasterWorkEstimate ForCogTile(CogMetadata metadata, long compressedTileBytes)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var width = Math.Max(1, metadata.TileWidth);
        var height = Math.Max(1, metadata.TileHeight);
        var bands = Math.Max(1, metadata.BandCount);
        var bytesPerSample = Math.Max(1, metadata.BitsPerSample / 8);
        var cells = SaturatingMultiply(width, height);
        var decodedBytes = SaturatingMultiply(cells, SaturatingMultiply(bands, bytesPerSample));

        return new RasterWorkEstimate
        {
            Surface = RasterSurface.Cog,
            Operation = "tile",
            OutputCells = cells,
            Sources = 1,
            Bands = bands,
            DecodedBytes = decodedBytes,
            ObjectRangeBytes = Math.Max(0L, compressedTileBytes),
            RangeCount = 1
        };
    }

    // Drawing a stored tile holds its input and output bands as doubles, and the finished picture.
    public static RasterWorkEstimate ForRenderedCogTile(CogMetadata metadata, long compressedTileBytes, int drawnBands)
    {
        var stored = ForCogTile(metadata, compressedTileBytes);
        var renderedBytes = SaturatingMultiply(
            stored.OutputCells,
            SaturatingAdd(SaturatingMultiply(Math.Max(1, drawnBands), sizeof(double)), DefaultRgbaBytesPerPixel));
        return stored with { DecodedBytes = SaturatingAdd(stored.DecodedBytes, renderedBytes) };
    }

    public static RasterWorkEstimate ForWarpedCogTile(WarpedCogWorkInput input)
    {
        ArgumentNullException.ThrowIfNull(input.Metadata);
        var metadata = input.Metadata;
        var bands = Math.Max(1, metadata.BandCount);
        var bytesPerSample = Math.Max(1, metadata.BitsPerSample / 8);
        var sourceCells = SaturatingMultiply(Math.Max(1, metadata.TileWidth), Math.Max(1, metadata.TileHeight));
        var tileCount = Math.Max(1, input.TileCount);
        var sourceDecodedBytes = SaturatingMultiply(SaturatingMultiply(sourceCells, tileCount), SaturatingMultiply(bands, bytesPerSample));
        var outputCells = SaturatingMultiply(Math.Max(1, input.OutputWidth), Math.Max(1, input.OutputHeight));

        return new RasterWorkEstimate
        {
            Surface = RasterSurface.Cog,
            Operation = "tile",
            OutputCells = outputCells,
            Sources = 1,
            Bands = bands,
            DecodedBytes = SaturatingAdd(sourceDecodedBytes, SaturatingMultiply(outputCells, SaturatingMultiply(bands, DefaultRgbaBytesPerPixel))),
            ObjectRangeBytes = Math.Max(0L, input.CompressedRangeBytes),
            RangeCount = Math.Max(1, input.RangeCount)
        };
    }

    private static long ComputeSubsetCells(ZarrSubsetRequest request)
    {
        long cells = 1;
        var rank = Math.Min(request.Start.Length, request.Stop.Length);
        for (var i = 0; i < rank; i++)
        {
            var span = Math.Max(1L, request.Stop[i] - request.Start[i]);
            cells = SaturatingMultiply(cells, span);
        }

        return cells;
    }

    private static long ComputeChunkCount(ZarrArrayMetadata array, ZarrSubsetRequest request)
    {
        long chunks = 1;
        var rank = Math.Min(array.Chunks.Length, Math.Min(request.Start.Length, request.Stop.Length));
        for (var i = 0; i < rank; i++)
        {
            var chunkSize = Math.Max(1, array.Chunks[i]);
            var start = Math.Max(0, request.Start[i]);
            var stop = Math.Max(start + 1, request.Stop[i]);
            var firstChunk = start / chunkSize;
            var lastChunk = (stop - 1) / chunkSize;
            chunks = SaturatingMultiply(chunks, (lastChunk - firstChunk) + 1L);
        }

        return chunks;
    }

    private static long ComputeChunkDecodedBytes(ZarrArrayMetadata array, int elementBytes)
    {
        long cells = 1;
        foreach (var dimension in array.Chunks)
        {
            cells = SaturatingMultiply(cells, Math.Max(1L, dimension));
        }

        return SaturatingMultiply(cells, elementBytes);
    }

    private static int ResolveZarrElementBytes(string dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType))
        {
            return 4;
        }

        var span = dataType.AsSpan().Trim();
        var digitsStart = span.Length;
        while (digitsStart > 0 && char.IsAsciiDigit(span[digitsStart - 1]))
        {
            digitsStart--;
        }

        if (digitsStart < span.Length && int.TryParse(span[digitsStart..], out var number) && number > 0)
        {
            return span[0] is '<' or '>' or '|' ? number : Math.Max(1, number / 8);
        }

        return 4;
    }

    private static bool IsCompressedZarr(string? compressor)
        => !string.IsNullOrWhiteSpace(compressor)
            && !string.Equals(compressor, "none", StringComparison.OrdinalIgnoreCase);

    private static long SaturatingMultiply(long left, long right)
    {
        if (left <= 0 || right <= 0)
        {
            return 0;
        }

        return left > long.MaxValue / right ? long.MaxValue : left * right;
    }

    private static long SaturatingAdd(long left, long right)
        => left > long.MaxValue - right ? long.MaxValue : left + right;
}

public readonly record struct GridRenderWorkInput
{
    public required RasterSurface Surface { get; init; }

    public required string Operation { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public int Bands { get; init; } = 1;

    public int BytesPerSample { get; init; } = 1;

    public int Sources { get; init; } = 1;

    public bool IncludesDatabaseRead { get; init; } = true;

    public string? PromotionProcessId { get; init; }

    public GridRenderWorkInput()
    {
    }
}

public readonly record struct WarpedCogWorkInput
{
    public required CogMetadata Metadata { get; init; }

    public required long CompressedRangeBytes { get; init; }

    public required int TileCount { get; init; }

    public required int RangeCount { get; init; }

    public required int OutputWidth { get; init; }

    public required int OutputHeight { get; init; }
}
