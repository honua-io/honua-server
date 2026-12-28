// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.TileCachePackage.Abstractions;
using Honua.Core.Features.TileCachePackage.Domain;

namespace Honua.Core.Features.TileCachePackage.Services;

public sealed partial class GeoServicesTileCachePackageReader : ITileCachePackageReader
{
    // Compact Cache V2 constants (GSR spec).
    private const int CompactV2HeaderSize = 64;
    private const int CompactV2BlockEdge = 128;          // tiles per bundle row/column
    private const int CompactV2IndexEntries = CompactV2BlockEdge * CompactV2BlockEdge; // 16384
    private const int CompactV2IndexSize = CompactV2IndexEntries * 8;                  // 131072
    private const int CompactV2SizeShift = 40;
    private const long CompactV2OffsetMask = 0xFF_FFFF_FFFFL; // low 40 bits

    internal const int MaxBundleBytes = 256 * 1024 * 1024;

    internal const int MaxExplodedTileBytes = 8 * 1024 * 1024;

    internal const int MaxDescriptorBytes = 4 * 1024 * 1024;

    internal const long MaxDecompressedBytes = 2L * 1024 * 1024 * 1024;

    internal const int MaxArchiveEntries = 100_000;

    private const int MaxTileOriginCharacters = 256;

    private const int MaxInitialBufferCapacity = 64 * 1024;

    private readonly long _maxDecompressedBytes;

    public GeoServicesTileCachePackageReader() : this(MaxDecompressedBytes)
    {
    }

    internal GeoServicesTileCachePackageReader(long maxDecompressedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDecompressedBytes, 1);
        _maxDecompressedBytes = maxDecompressedBytes;
    }

    private sealed class DecompressionBudget(long remaining, long archiveLength = long.MaxValue)
    {
        public long Remaining = remaining;
        public long ArchiveLength { get; } = archiveLength;
    }

    private static InvalidDataException DecompressedLimitExceeded()
        => new($"Tile-cache package exceeds the {MaxDecompressedBytes}-byte decompressed limit.");

    private static long ResolveArchiveLength(Stream package)
        => package.CanSeek ? package.Length : long.MaxValue;

    public bool CanRead(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var ext = Path.GetExtension(fileName);
        return ext.Equals(".tpk", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tpkx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".vtpk", StringComparison.OrdinalIgnoreCase);
    }

    public Task<TileCachePackageDescriptor> ReadDescriptorAsync(
        Stream package,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);

        ZipDirectoryLimits.Ensure(package, MaxArchiveEntries);
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        ValidateArchiveEntryCount(archive, MaxArchiveEntries);
        var descriptor = ReadDescriptorCore(archive, new DecompressionBudget(_maxDecompressedBytes, ResolveArchiveLength(package)), cancellationToken);
        return Task.FromResult(descriptor);
    }

    public async IAsyncEnumerable<TileCachePackageTile> ReadTilesAsync(
        Stream package,
        TileCachePackageDescriptor descriptor,
        int minZoom,
        int maxZoom,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(descriptor);

        ZipDirectoryLimits.Ensure(package, MaxArchiveEntries);
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        ValidateArchiveEntryCount(archive, MaxArchiveEntries);
        var budget = new DecompressionBudget(_maxDecompressedBytes, ResolveArchiveLength(package));
        var bundles = new BundleSelection(archive, descriptor, (minZoom, maxZoom));
        EnsureTileCount(CountTiles(bundles, budget, cancellationToken));

        IEnumerable<TileCachePackageTile> tiles = descriptor.StorageFormat switch
        {
            TileCacheStorageFormat.CompactV2 => ReadCompactV2Tiles(bundles, budget, cancellationToken),
            TileCacheStorageFormat.Exploded => ReadExplodedTiles(archive, descriptor, minZoom, maxZoom, budget, cancellationToken),
            _ => throw new NotSupportedException($"Unsupported tile-cache storage format: {descriptor.StorageFormat}.")
        };

        foreach (var tile in tiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return tile;
            await Task.Yield();
        }
    }

    private static TileCachePackageDescriptor ReadDescriptorCore(
        ZipArchive archive,
        DecompressionBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Prefer root.json (.tpkx/.vtpk Compact Cache V2). The .vtpk variant nests it
        // under p12/, the .tpkx variant places it at the archive root.
        var rootEntry = FindEntry(archive, "root.json");
        if (rootEntry != null)
        {
            return ReadCompactV2Descriptor(rootEntry, budget, cancellationToken);
        }

        // Fall back to conf.xml (older exploded raster .tpk).
        var confEntry = FindEntry(archive, "conf.xml");
        if (confEntry != null)
        {
            return ReadExplodedDescriptor(confEntry, budget, cancellationToken);
        }

        throw new InvalidDataException(
            "Tile-cache package does not contain a recognized descriptor (root.json or conf.xml).");
    }

    private static TileCachePackageDescriptor ReadCompactV2Descriptor(
        ZipArchiveEntry rootEntry,
        DecompressionBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReadBounded(rootEntry, MaxDescriptorBytes, budget);
        var root = JsonSerializer.Deserialize(bytes, TileCachePackageJsonContext.Default.GeoServicesRootJson);

        if (root?.TileInfo is null)
        {
            throw new InvalidDataException("Tile-cache package root.json is missing tileInfo.");
        }

        var storageFormat = root.StorageInfo?.StorageFormat ?? string.Empty;
        if (!storageFormat.Contains("CompactV2", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"Tile-cache package storage format '{storageFormat}' is not supported; only Compact Cache V2 packages (.tpkx/.vtpk) and exploded rasters (.tpk) are read.");
        }

        var format = root.TileInfo.Format ?? string.Empty;
        var (dataType, contentType) = ResolveFormat(format);

        var wkid = root.TileInfo.SpatialReference?.LatestWkid
            ?? root.TileInfo.SpatialReference?.Wkid
            ?? 0;

        var (minLevel, maxLevel) = ResolveLevels(root.TileInfo.Lods);
        var tileSize = root.TileInfo.Cols ?? root.TileInfo.Rows ?? 256;
        var scheme = TileCachePackageScheme.Resolve(
            wkid,
            root.TileInfo.Origin?.X,
            root.TileInfo.Origin?.Y,
            tileSize,
            ToLodSamples(root.TileInfo.Lods));

        // The directory prefix the .bundle files sit under, relative to the archive
        // root. root.json carries it relative to its own location (e.g. "./tile"); we
        // resolve it against the descriptor entry's directory so .vtpk (p12/) and .tpkx
        // (root) both work.
        var bundlesPath = NormalizeBundlesPath(rootEntry.FullName, root.TileBundlesPath ?? "./tile");

        return new TileCachePackageDescriptor
        {
            StorageFormat = TileCacheStorageFormat.CompactV2,
            DataType = dataType,
            ContentType = contentType,
            TileMatrixSetIdentifier = scheme.Identifier,
            Wkid = wkid,
            TileSize = tileSize,
            MinLevel = minLevel,
            MaxLevel = maxLevel,
            Title = string.IsNullOrWhiteSpace(root.Name) ? null : root.Name,
            TileBundlesPath = bundlesPath,
            Assumption = scheme.Assumption
        };
    }

    private static bool TryParseScalarTileOrigin(string text, out double x, out double y)
    {
        x = 0;
        y = 0;
        var parts = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y);
    }

    private static TileCachePackageDescriptor ReadExplodedDescriptor(
        ZipArchiveEntry confEntry,
        DecompressionBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? format = null;
        int? wkid = null;
        int? latestWkid = null;
        int? tileCols = null;
        double? originX = null;
        double? originY = null;
        var lods = new List<TileCacheLodSample>();

        var bytes = ReadBounded(confEntry, MaxDescriptorBytes, budget);
        using (var stream = new MemoryStream(bytes, writable: false))
        {
            using var innerReader = XmlReader.Create(stream, new XmlReaderSettings
            {
                IgnoreComments = true,
                IgnoreWhitespace = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxDescriptorBytes,
                MaxCharactersFromEntities = 1024
            });
            using var reader = new BoundedDepthXmlReader(innerReader, XmlReaderLimits.Default);

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                switch (reader.LocalName)
                {
                    case "CacheTileFormat":
                        format = ReadElementText(reader);
                        break;
                    case "WKID":
                        if (int.TryParse(ReadElementText(reader), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedWkid))
                        {
                            wkid = parsedWkid;
                        }

                        break;
                    case "LatestWKID":
                        if (int.TryParse(ReadElementText(reader), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLatest))
                        {
                            latestWkid = parsedLatest;
                        }

                        break;
                    case "TileCols":
                        if (int.TryParse(ReadElementText(reader), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCols))
                        {
                            tileCols = parsedCols;
                        }

                        break;
                    case "TileOrigin":
                        (originX, originY) = ReadTileOrigin(reader);
                        break;
                    case "LODInfo":
                        int? level = null;
                        double? resolution = null;
                        double? scale = null;
                        using (var lod = reader.ReadSubtree())
                        {
                            while (lod.Read())
                            {
                                if (lod.NodeType != XmlNodeType.Element)
                                {
                                    continue;
                                }

                                switch (lod.LocalName)
                                {
                                    case "LevelID":
                                        if (int.TryParse(ReadElementText(lod), NumberStyles.Integer, CultureInfo.InvariantCulture, out var levelId))
                                        {
                                            level = levelId;
                                        }

                                        break;
                                    case "Resolution":
                                        if (double.TryParse(ReadElementText(lod), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedResolution))
                                        {
                                            resolution = parsedResolution;
                                        }

                                        break;
                                    case "Scale":
                                        if (double.TryParse(ReadElementText(lod), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedScale))
                                        {
                                            scale = parsedScale;
                                        }

                                        break;
                                }
                            }
                        }

                        if (level.HasValue)
                        {
                            lods.Add(new TileCacheLodSample(level.Value, resolution, scale));
                        }

                        break;
                }
            }
        }

        var (dataType, contentType) = ResolveFormat(format ?? "PNG");
        if (dataType != TileCacheDataType.Raster)
        {
            throw new NotSupportedException("Exploded tile caches are raster-only; vector packages must use Compact Cache V2 (.vtpk).");
        }

        var resolvedWkid = latestWkid ?? wkid ?? 0;
        var tileSize = tileCols ?? 256;
        var scheme = TileCachePackageScheme.Resolve(resolvedWkid, originX, originY, tileSize, lods);
        var minLevel = lods.Count == 0 ? 0 : lods.Min(static lod => lod.Level);
        var maxLevel = lods.Count == 0 ? 0 : lods.Max(static lod => lod.Level);

        return new TileCachePackageDescriptor
        {
            StorageFormat = TileCacheStorageFormat.Exploded,
            DataType = dataType,
            ContentType = contentType,
            TileMatrixSetIdentifier = scheme.Identifier,
            Wkid = resolvedWkid,
            TileSize = tileSize,
            MinLevel = minLevel,
            MaxLevel = maxLevel,
            Title = null,
            TileBundlesPath = string.Empty,
            Assumption = scheme.Assumption
        };
    }

    internal static IEnumerable<TileCachePackageTile> DecodeCompactV2Bundle(
        byte[] bundle,
        int level,
        int baseRow,
        int baseCol,
        CancellationToken cancellationToken)
    {
        if (bundle.Length < CompactV2HeaderSize + CompactV2IndexSize)
        {
            throw new InvalidDataException("A Compact Cache V2 bundle ends before its tile index.");
        }

        var entries = new List<CompactV2IndexEntry>(64);
        for (var i = 0; i < CompactV2IndexEntries; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var indexPos = CompactV2HeaderSize + (i * 8);
            var indexValue = BinaryPrimitives.ReadInt64LittleEndian(bundle.AsSpan(indexPos, 8));
            var offset = indexValue & CompactV2OffsetMask;
            // Use a logical (unsigned) right shift so that tiles whose encoded size has bit 23
            // set (≥ 8 MB) are not sign-extended into a negative Int32, which would cause the
            // size <= 0 guard below to silently skip them.
            var size = (int)((ulong)indexValue >> CompactV2SizeShift);
            if (size <= 0)
            {
                continue;
            }

            if (offset + size > bundle.Length)
            {
                throw new InvalidDataException("A Compact Cache V2 bundle ends inside a tile.");
            }

            entries.Add(new CompactV2IndexEntry(i, offset, size));
        }

        RejectAliasedBundleEntries(entries, bundle.Length);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Index is row-major within the 128x128 block.
            var rowInBlock = entry.Index / CompactV2BlockEdge;
            var colInBlock = entry.Index % CompactV2BlockEdge;
            var content = new byte[entry.Size];
            Array.Copy(bundle, entry.Offset, content, 0, entry.Size);

            yield return new TileCachePackageTile
            {
                Z = level,
                X = baseCol + colInBlock,
                Y = baseRow + rowInBlock,
                Content = content
            };
        }
    }

    // Reject overlapping ranges to prevent repeated copies of the same bundle bytes.
    // The full bundle byte length was already charged to the decompression budget by ReadBounded,
    // so non-overlapping ranges inside the bundle must not be charged a second time.
    private static void RejectAliasedBundleEntries(
        List<CompactV2IndexEntry> entries,
        long bundleLength)
    {
        var ordered = entries.ToArray();
        Array.Sort(ordered, static (left, right) =>
        {
            var byOffset = left.Offset.CompareTo(right.Offset);
            return byOffset != 0 ? byOffset : left.Index.CompareTo(right.Index);
        });

        long coveredEnd = 0;
        long tileBytes = 0;
        foreach (var entry in ordered)
        {
            if (entry.Offset < coveredEnd)
            {
                throw new InvalidDataException(
                    "Compact Cache V2 bundle index contains overlapping tile ranges.");
            }

            coveredEnd = entry.Offset + entry.Size;
            tileBytes += entry.Size;
            if (tileBytes > bundleLength)
            {
                throw new InvalidDataException(
                    "Compact Cache V2 bundle index exceeds the bundle byte length.");
            }
        }
    }

    private readonly record struct CompactV2IndexEntry(int Index, long Offset, int Size);

    private static IEnumerable<TileCachePackageTile> ReadExplodedTiles(
        ZipArchive archive,
        TileCachePackageDescriptor descriptor,
        int minZoom,
        int maxZoom,
        DecompressionBudget budget,
        CancellationToken cancellationToken)
    {
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryParseExplodedTilePath(entry.FullName, out var level, out var row, out var col))
            {
                continue;
            }

            if (level < minZoom || level > maxZoom)
            {
                continue;
            }

            var content = ReadBounded(entry, MaxExplodedTileBytes, budget);

            yield return new TileCachePackageTile
            {
                Z = level,
                X = col,
                Y = row,
                Content = content
            };
        }
    }

    // -------- helpers --------

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string fileName)
    {
        // The descriptor may sit at the archive root (.tpkx) or under a prefix such
        // as p12/ (.vtpk); take the shallowest match so we anchor bundle resolution
        // at the right directory.
        ZipArchiveEntry? best = null;
        var bestDepth = int.MaxValue;
        foreach (var entry in archive.Entries)
        {
            if (!Path.GetFileName(entry.FullName).Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var depth = entry.FullName.Count(c => c == '/');
            if (depth < bestDepth)
            {
                bestDepth = depth;
                best = entry;
            }
        }

        return best;
    }

    private static (TileCacheDataType DataType, string ContentType) ResolveFormat(string format)
    {
        var f = format.Trim();
        if (f.StartsWith("PBF", StringComparison.OrdinalIgnoreCase)
            || f.Contains("VECTOR", StringComparison.OrdinalIgnoreCase)
            || f.Contains("MVT", StringComparison.OrdinalIgnoreCase))
        {
            return (TileCacheDataType.Vector, "application/vnd.mapbox-vector-tile");
        }

        if (f.StartsWith("JPG", StringComparison.OrdinalIgnoreCase)
            || f.StartsWith("JPEG", StringComparison.OrdinalIgnoreCase))
        {
            return (TileCacheDataType.Raster, "image/jpeg");
        }

        // PNG, PNG8/24/32, MIXED (PNG-with-JPEG) all serve as PNG by default.
        return (TileCacheDataType.Raster, "image/png");
    }

    private static (int Min, int Max) ResolveLevels(GeoServicesLod[]? lods)
    {
        if (lods is null || lods.Length == 0)
        {
            return (0, 0);
        }

        var min = int.MaxValue;
        var max = int.MinValue;
        foreach (var lod in lods)
        {
            if (lod.Level < min)
            {
                min = lod.Level;
            }

            if (lod.Level > max)
            {
                max = lod.Level;
            }
        }

        return (min, max);
    }

    private static List<TileCacheLodSample> ToLodSamples(GeoServicesLod[]? lods)
    {
        var samples = new List<TileCacheLodSample>(lods?.Length ?? 0);
        if (lods is null)
        {
            return samples;
        }

        foreach (var lod in lods)
        {
            samples.Add(new TileCacheLodSample(lod.Level, lod.Resolution, lod.Scale));
        }

        return samples;
    }

    // Honua's own tile-package writer emits "x y" text. GSR conf.xml
    // emits nested X and Y elements. Either form is a real origin.
    private static (double? X, double? Y) ReadTileOrigin(XmlReader reader)
    {
        double? x = null;
        double? y = null;
        var scalar = new StringBuilder();
        using var origin = reader.ReadSubtree();
        while (origin.Read())
        {
            if (origin.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
            {
                AppendTileOriginText(scalar, origin.Value);
            }
            else if (origin is { NodeType: XmlNodeType.Element, LocalName: "X" })
            {
                x = ReadOrdinate(origin) ?? x;
            }
            else if (origin is { NodeType: XmlNodeType.Element, LocalName: "Y" })
            {
                y = ReadOrdinate(origin) ?? y;
            }
        }

        return x is null && y is null && TryParseScalarTileOrigin(scalar.ToString(), out var scalarX, out var scalarY)
            ? (scalarX, scalarY)
            : (x, y);
    }

    private static double? ReadOrdinate(XmlReader reader)
        => double.TryParse(ReadElementText(reader), NumberStyles.Float, CultureInfo.InvariantCulture, out var ordinate) ? ordinate : null;

    private static void AppendTileOriginText(StringBuilder scalar, string text)
    {
        if (scalar.Length + text.Length > MaxTileOriginCharacters)
        {
            throw new InvalidDataException(
                $"The tile-cache package's TileOrigin text is longer than the maximum of {MaxTileOriginCharacters} characters.");
        }

        scalar.Append(text);
    }

    // ReadElementContentAsString already advances past the end tag, so the text is taken through a subtree and the caller's next Read still lands on the next sibling.
    private static string ReadElementText(XmlReader reader)
    {
        using var element = reader.ReadSubtree();
        element.Read();
        return element.ReadElementContentAsString();
    }

    private static byte[] ReadBounded(ZipArchiveEntry entry, int maxEntryBytes, DecompressionBudget budget)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(budget);
        var spec = new BoundedEntrySpec
        {
            Name = entry.FullName,
            DeclaredLength = entry.Length,
            CompressedLength = entry.CompressedLength,
            MaxEntryBytes = maxEntryBytes,
        };
        return ReadBounded(entry.Open, spec, budget);
    }

    internal static byte[] ReadBounded(Stream stream, long declaredLength, int maxEntryBytes, ref long remainingBudget)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var budget = new DecompressionBudget(remainingBudget);
        var spec = new BoundedEntrySpec
        {
            Name = "entry",
            DeclaredLength = declaredLength,
            CompressedLength = -1,
            MaxEntryBytes = maxEntryBytes,
        };
        var bytes = ReadBounded(() => stream, spec, budget);
        remainingBudget = budget.Remaining;
        return bytes;
    }

    internal static void ValidateArchiveEntryCount(ZipArchive archive, int maxEntries)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (archive.Entries.Count > maxEntries)
        {
            throw new InvalidDataException(
                $"Tile-cache package contains {archive.Entries.Count:N0} archive entries, which exceeds the maximum of {maxEntries:N0}.");
        }
    }

    // A declared length of zero is still copied under the cap, so a length-less deflate stream cannot expand without bound.
    private static byte[] ReadBounded(
        Func<Stream> open,
        BoundedEntrySpec spec,
        DecompressionBudget budget)
    {
        if (spec.DeclaredLength < 0)
        {
            throw new InvalidDataException($"Tile-cache entry '{spec.Name}' has an invalid size.");
        }

        if (spec.DeclaredLength > spec.MaxEntryBytes)
        {
            throw new InvalidDataException(
                $"Tile-cache entry '{spec.Name}' is {spec.DeclaredLength} bytes, which exceeds the {spec.MaxEntryBytes}-byte limit.");
        }

        if (spec.DeclaredLength > budget.Remaining)
        {
            throw DecompressedLimitExceeded();
        }

        EnsureCompressionRatio(spec, spec.DeclaredLength, budget.ArchiveLength);

        var hardCap = spec.DeclaredLength > 0
            ? (int)Math.Min(spec.DeclaredLength, Math.Min(spec.MaxEntryBytes, budget.Remaining))
            : (int)Math.Min(spec.MaxEntryBytes, budget.Remaining);

        var initialCapacity = spec.DeclaredLength > 0
            ? (int)Math.Min(spec.DeclaredLength, Math.Min(hardCap, MaxInitialBufferCapacity))
            : 0;

        using var stream = open();
        using var buffer = new MemoryStream(initialCapacity);
        var rented = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            long total = 0;
            while ((read = stream.Read(rented, 0, rented.Length)) > 0)
            {
                total += read;
                if (total > hardCap || total > budget.Remaining)
                {
                    throw new InvalidDataException(
                        $"Tile-cache entry '{spec.Name}' exceeds the {spec.MaxEntryBytes}-byte limit.");
                }

                EnsureCompressionRatio(spec, total, budget.ArchiveLength);
                buffer.Write(rented, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        budget.Remaining -= buffer.Length;
        return buffer.ToArray();
    }

    internal static string NormalizeBundlesPath(string rootEntryFullName, string tileBundlesPath)
    {
        var rootDir = rootEntryFullName.Contains('/')
            ? rootEntryFullName[..rootEntryFullName.LastIndexOf('/')]
            : string.Empty;

        var relative = tileBundlesPath.Replace('\\', '/').Trim();
        if (relative.StartsWith("./", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        relative = relative.Trim('/');

        if (rootDir.Length == 0)
        {
            return relative;
        }

        return relative.Length == 0 ? rootDir : $"{rootDir}/{relative}";
    }

    internal static bool TryParseBundleName(string fullName, out int level, out int baseRow, out int baseCol)
    {
        level = 0;
        baseRow = 0;
        baseCol = 0;

        var fileName = Path.GetFileNameWithoutExtension(fullName); // R{rrrr}C{cccc}
        var dir = Path.GetFileName(Path.GetDirectoryName(fullName.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty);

        if (dir.Length < 2 || (dir[0] != 'L' && dir[0] != 'l'))
        {
            return false;
        }

        if (!int.TryParse(dir.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out level))
        {
            return false;
        }

        return TryParseRowCol(fileName, out baseRow, out baseCol);
    }

    private static bool TryParseRowCol(string token, out int row, out int col)
    {
        row = 0;
        col = 0;

        if (token.Length < 3 || (token[0] != 'R' && token[0] != 'r'))
        {
            return false;
        }

        var cIndex = token.IndexOf('C', 1);
        if (cIndex < 0)
        {
            cIndex = token.IndexOf('c', 1);
        }

        if (cIndex <= 1 || cIndex == token.Length - 1)
        {
            return false;
        }

        var rowHex = token.AsSpan(1, cIndex - 1);
        var colHex = token.AsSpan(cIndex + 1);

        return int.TryParse(rowHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out row)
            && int.TryParse(colHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out col);
    }

    internal static bool TryParseExplodedTilePath(string fullName, out int level, out int row, out int col)
    {
        level = 0;
        row = 0;
        col = 0;

        var normalized = fullName.Replace('\\', '/');
        if (!normalized.Contains("_alllayers/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var ext = Path.GetExtension(normalized);
        if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return false;
        }

        var colToken = Path.GetFileNameWithoutExtension(parts[^1]); // C{8hex}
        var rowToken = parts[^2];                                   // R{8hex}
        var levelToken = parts[^3];                                 // L{zz}

        if (levelToken.Length < 2 || (levelToken[0] != 'L' && levelToken[0] != 'l'))
        {
            return false;
        }

        if (!int.TryParse(levelToken.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out level))
        {
            return false;
        }

        if (rowToken.Length < 2 || (rowToken[0] != 'R' && rowToken[0] != 'r'))
        {
            return false;
        }

        if (colToken.Length < 2 || (colToken[0] != 'C' && colToken[0] != 'c'))
        {
            return false;
        }

        return int.TryParse(rowToken.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out row)
            && int.TryParse(colToken.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out col);
    }
}
