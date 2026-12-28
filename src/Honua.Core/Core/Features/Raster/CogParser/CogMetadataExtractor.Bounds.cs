// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Core.Features.Raster.CogParser;

public sealed partial class CogMetadataExtractor
{
    private const int MaxBandArrayElements = 1024;
    private const int MaxGeoKeyDirectoryElements = 32 * 1024;
    private const int MaxTiepointElements = 6 * 256;
    private const int MaxTotalTileIndexEntries = 1_000_000;
    private const int MaxTotalMetadataReadBytes = 16 * 1024 * 1024;

    private static int ReadPositiveDimension(IfdEntry entry, string errorMessage)
    {
        if (entry.ValueOrOffset is <= 0 or > int.MaxValue)
        {
            throw new InvalidDataException(errorMessage);
        }

        return (int)entry.ValueOrOffset;
    }

    private static long ComputeMaxExpectedTileCount(IfdLevelState level)
    {
        if (level.Width <= 0 || level.Height <= 0)
        {
            throw new InvalidDataException("COG file does not contain valid image dimensions.");
        }

        if (level.TileWidth <= 0 || level.TileHeight <= 0)
        {
            throw new InvalidDataException("COG file does not contain valid tile dimensions.");
        }

        var tilesAcross = ((long)level.Width + level.TileWidth - 1) / level.TileWidth;
        var tilesDown = ((long)level.Height + level.TileHeight - 1) / level.TileHeight;
        var planeCount = level.PlanarConfiguration == 2 ? Math.Max(1L, level.SamplesPerPixel) : 1L;
        try
        {
            return checked(tilesAcross * tilesDown * planeCount);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("COG tile grid dimensions exceed supported bounds.", ex);
        }
    }

    private static int GetValidatedExternalArrayByteCount(IfdEntry entry, long maxElements)
    {
        if (entry.ValueOrOffset < 0)
        {
            throw new InvalidDataException(
                $"TIFF IFD entry (tag {entry.Tag}) declares a negative external offset {entry.ValueOrOffset}.");
        }

        if (entry.Count <= 0 || entry.Count > maxElements)
        {
            throw new InvalidDataException(
                $"TIFF IFD entry (tag {entry.Tag}) declares {entry.Count} external values, outside the supported range of 1-{maxElements}.");
        }

        var totalBytes = entry.Count * TiffConstants.GetTypeSize(entry.Type);
        if (totalBytes <= 0 || totalBytes > MaxTotalMetadataReadBytes)
        {
            throw new InvalidDataException(
                $"TIFF IFD entry (tag {entry.Tag}) requires {totalBytes} external bytes, exceeding the maximum allowed metadata read budget of {MaxTotalMetadataReadBytes} bytes.");
        }

        return (int)totalBytes;
    }

    private readonly record struct BoundedEntryRead(IfdEntry Entry, long MaxElements);

    private sealed class HeaderSliceReader(int initialBytesRead)
    {
        private long _remainingReadBytes = Math.Max(0L, MaxTotalMetadataReadBytes - Math.Max(0, initialBytesRead));
        private long _remainingTileIndexEntries = MaxTotalTileIndexEntries;

        public required ICloudRangeReader Reader { get; init; }

        public required string Bucket { get; init; }

        public required string Key { get; init; }

        public required byte[] Header { get; init; }

        public required TiffIfdParser Parser { get; init; }

        public void ReserveTileIndexEntries(long count)
        {
            if (count < 0 || count > _remainingTileIndexEntries)
            {
                throw new InvalidDataException(
                    $"COG tile indexes exceed the maximum allowed total of {MaxTotalTileIndexEntries} tiles across all IFDs.");
            }

            _remainingTileIndexEntries -= count;
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadExactAsync(long offset, int length, CancellationToken ct)
        {
            if (offset < 0 || length < 0)
            {
                throw new InvalidDataException($"Invalid TIFF metadata range (offset {offset}, length {length}).");
            }

            if (offset <= Header.Length)
            {
                var available = Header.Length - (int)offset;
                if (length <= available)
                {
                    return ValueTask.FromResult<ReadOnlyMemory<byte>>(Header.AsMemory((int)offset, length));
                }

                if (Header.Length < InitialReadSize)
                {
                    return ValueTask.FromResult<ReadOnlyMemory<byte>>(Header.AsMemory((int)offset, available));
                }
            }

            return ReadRemoteAsync(offset, length, ct);
        }

        private async ValueTask<ReadOnlyMemory<byte>> ReadRemoteAsync(long offset, int length, CancellationToken ct)
        {
            if (length > _remainingReadBytes)
            {
                throw new InvalidDataException(
                    $"COG metadata reads exceed the maximum allowed budget of {MaxTotalMetadataReadBytes} bytes.");
            }

            _remainingReadBytes -= length;
            return await Reader.ReadRangeAsync(Bucket, Key, offset, length, ct).ConfigureAwait(false);
        }
    }
}
