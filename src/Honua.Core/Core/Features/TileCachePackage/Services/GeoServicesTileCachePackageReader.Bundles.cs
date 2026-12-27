// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Honua.Core.Features.TileCachePackage.Domain;

namespace Honua.Core.Features.TileCachePackage.Services;

public sealed partial class GeoServicesTileCachePackageReader
{
    // The decompressed limit leaves about 200 bytes for each of this many tiles, less than a usual tile needs.
    private const int MaxTiles = 10_000_000;

    internal const long MaxCompressionRatio = 200;

    // Sparse Compact Cache V2 bundles carry a 128 KiB index that compresses heavily when mostly empty.
    internal const long CompressionRatioCheckMinBytes = 1024 * 1024;

    private sealed class BoundedEntrySpec
    {
        public required string Name { get; init; }
        public required long DeclaredLength { get; init; }
        public required long CompressedLength { get; init; }
        public required int MaxEntryBytes { get; init; }
    }

    private static void EnsureCompressionRatio(
        BoundedEntrySpec spec,
        long uncompressedBytes,
        long archiveLength)
    {
        if (spec.CompressedLength < 0 || uncompressedBytes <= CompressionRatioCheckMinBytes)
        {
            return;
        }

        var effectiveCompressed = Math.Min(spec.CompressedLength, archiveLength);
        if (effectiveCompressed <= 0 ||
            (effectiveCompressed <= long.MaxValue / MaxCompressionRatio &&
             uncompressedBytes > effectiveCompressed * MaxCompressionRatio))
        {
            throw new InvalidDataException(
                $"Tile-cache entry '{spec.Name}' exceeds the maximum compression ratio of {MaxCompressionRatio}:1.");
        }
    }

    private sealed record BundleSelection(ZipArchive Archive, TileCachePackageDescriptor Descriptor, (int Min, int Max) Zoom);

    private readonly record struct BundleOrigin(int Level, int Row, int Column);

    private readonly record struct Bundle(ZipArchiveEntry Entry, BundleOrigin Origin);

    private static IEnumerable<TileCachePackageTile> ReadCompactV2Tiles(
        BundleSelection selection, DecompressionBudget budget, CancellationToken cancellationToken)
    {
        foreach (var (entry, origin) in FindBundles(selection))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Compact Cache V2 bundles must be read with random access; ZIP entry
            // streams are forward-only, so materialize the bundle under the byte cap.
            var bundle = ReadBounded(entry, MaxBundleBytes, budget);

            foreach (var tile in DecodeCompactV2Bundle(bundle, origin.Level, origin.Row, origin.Column, budget, cancellationToken))
            {
                yield return tile;
            }
        }
    }

    private static IEnumerable<Bundle> FindBundles(BundleSelection selection)
    {
        var prefix = selection.Descriptor.TileBundlesPath.Length == 0
            ? string.Empty
            : selection.Descriptor.TileBundlesPath + "/";

        foreach (var entry in selection.Archive.Entries)
        {
            if (entry.FullName.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase)
                && entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && TryParseBundleName(entry.FullName, out var level, out var baseRow, out var baseCol)
                && level >= selection.Zoom.Min && level <= selection.Zoom.Max)
            {
                yield return new Bundle(entry, new BundleOrigin(level, baseRow, baseCol));
            }
        }
    }

    // Exploded packages hold one archive entry for each tile, so the entry limit already covers them.
    private static IEnumerable<int> CountTiles(
        BundleSelection selection, DecompressionBudget budget, CancellationToken cancellationToken)
    {
        if (selection.Descriptor.StorageFormat != TileCacheStorageFormat.CompactV2)
        {
            yield break;
        }

        var head = new byte[CompactV2HeaderSize + CompactV2IndexSize];
        foreach (var bundle in FindBundles(selection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.Remaining < head.Length)
            {
                throw DecompressedLimitExceeded();
            }

            using var stream = bundle.Entry.Open();
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            budget.Remaining -= read;
            yield return read < head.Length ? 0 : CountIndexedTiles(head.AsSpan(CompactV2HeaderSize));
        }
    }

    private static int CountIndexedTiles(ReadOnlySpan<byte> index)
    {
        var tiles = 0;
        foreach (var indexValue in MemoryMarshal.Cast<byte, ulong>(index))
        {
            tiles += indexValue >> CompactV2SizeShift != 0 ? 1 : 0;
        }

        return tiles;
    }

    private static void EnsureTileCount(IEnumerable<int> bundleTileCounts)
    {
        var tiles = 0L;
        foreach (var count in bundleTileCounts)
        {
            tiles += count;
            if (tiles > MaxTiles)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"The tile-cache package holds more than the maximum of {MaxTiles:N0} tiles. Import fewer zoom levels at a time."));
            }
        }
    }
}
