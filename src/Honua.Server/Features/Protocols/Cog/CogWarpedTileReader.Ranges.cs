// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Warp;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogWarpedTileReader
{
    private static async ValueTask<byte[][]?> ReadTilesBytesAsync(
        (CogPinnedRangeReader Reader, WarpReadContext Context) source,
        (ByteRange[] Ranges, IReadOnlyList<ByteRange> Coalesced) plan,
        CancellationToken cancellationToken)
    {
        var count = plan.Coalesced.Count;
        var chunks = new byte[count][];
        if (count == 1)
        {
            chunks[0] = await source.Reader.ReadRangeAsync(
                source.Context.Registration.Bucket,
                source.Context.Registration.ObjectKey,
                plan.Coalesced[0].Offset,
                (int)plan.Coalesced[0].Length,
                cancellationToken).ConfigureAwait(false);
        }
        else if (count > 1)
        {
            using var gate = new SemaphoreSlim(MaxConcurrentRangeReads, MaxConcurrentRangeReads);
            var tasks = new Task[count];
            for (var i = 0; i < count; i++)
            {
                var index = i;
                var range = plan.Coalesced[index];
                tasks[index] = ReadOneRangeAsync(source, (gate, range, chunks, index), cancellationToken);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        return SliceRanges(plan.Ranges, plan.Coalesced, chunks);
    }

    private static async Task ReadOneRangeAsync(
        (CogPinnedRangeReader Reader, WarpReadContext Context) source,
        (SemaphoreSlim Gate, ByteRange Range, byte[][] Chunks, int Index) slot,
        CancellationToken cancellationToken)
    {
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            slot.Chunks[slot.Index] = await source.Reader.ReadRangeAsync(
                source.Context.Registration.Bucket,
                source.Context.Registration.ObjectKey,
                slot.Range.Offset,
                (int)slot.Range.Length,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    // Sparse files omit empty tiles by giving them a zero offset and length; their pixels stay invalid.
    // Null when the tile index does not describe the image or points past the end of the object.
    private static StoredTiles? LocateStoredTiles(WarpReadContext context, IReadOnlyList<SourceTileCoord> tiles)
    {
        var overview = context.Overview;
        var tilesPerRow = (overview.Width + context.Metadata.TileWidth - 1) / context.Metadata.TileWidth;
        var stored = new List<SourceTileCoord>(tiles.Count);
        var ranges = new List<ByteRange>(tiles.Count);
        foreach (var tile in tiles)
        {
            var index = (tile.Row * tilesPerRow) + tile.Col;
            if (index < 0 || index >= overview.TileOffsets.Length || index >= overview.TileByteCounts.Length)
            {
                return null;
            }

            var (offset, length) = (overview.TileOffsets[index], overview.TileByteCounts[index]);
            if (length == 0)
            {
                continue;
            }

            if (offset < 0 || length < 0 || (context.Registration.ObjectSizeBytes is { } size && length > size - offset))
            {
                return null;
            }

            stored.Add(tile);
            ranges.Add(new ByteRange(offset, length));
        }

        return new StoredTiles(stored, [.. ranges]);
    }

    private static byte[][]? SliceRanges(ByteRange[] ranges, IReadOnlyList<ByteRange> coalesced, byte[][] chunks)
    {
        for (var i = 0; i < coalesced.Count; i++)
        {
            if (chunks[i].Length != coalesced[i].Length)
            {
                return null;
            }
        }

        var result = new byte[ranges.Length][];
        for (var i = 0; i < ranges.Length; i++)
        {
            var cIdx = 0;
            while (coalesced[cIdx].End < ranges[i].End)
            {
                cIdx++;
            }

            var start = (int)(ranges[i].Offset - coalesced[cIdx].Offset);
            result[i] = chunks[cIdx].AsSpan(start, (int)ranges[i].Length).ToArray();
        }

        return result;
    }
}
