// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.CogParser;

public sealed partial class CogMetadataExtractor : ICogMetadataReader
{
    // Prefetch 64 KiB so the TIFF header, IFD chain, GeoKeys, and small tile offset tables are
    // typically satisfied from a single cloud range request instead of 20-30 sequential round-trips.
    private const int InitialReadSize = 65536;
    private const int MaxOverviewLevels = 30;
    private const int MaxVisitedIfds = MaxOverviewLevels * 2;
    private const int EstimatedIfdEntries = 100;

    public async Task<CogMetadata> ReadMetadataAsync(
        ICloudRangeReader reader,
        string bucket,
        string key,
        CancellationToken cancellationToken = default)
    {
        var headerBytes = await reader.ReadRangeAsync(bucket, key, 0, InitialReadSize, cancellationToken).ConfigureAwait(false);
        var (parser, firstIfdOffset) = TiffIfdParser.ParseHeader(headerBytes);
        var source = new HeaderSliceReader(headerBytes.Length)
        {
            Reader = reader,
            Bucket = bucket,
            Key = key,
            Header = headerBytes,
            Parser = parser,
        };

        var overviewLevels = new List<CogOverviewLevel>();
        var visitedOffsets = new HashSet<long>();
        var baseState = new BaseImageState { IsLittleEndian = parser.IsLittleEndian };
        var currentOffset = firstIfdOffset;
        var everyMaskIsUsable = true;

        while (currentOffset > 0 && overviewLevels.Count < MaxOverviewLevels && visitedOffsets.Count < MaxVisitedIfds)
        {
            if (!visitedOffsets.Add(currentOffset))
            {
                throw new InvalidDataException($"Cyclic TIFF IFD offset {currentOffset} detected.");
            }

            var (entries, nextIfdOffset) = await ReadIfdAsync(source, currentOffset, cancellationToken).ConfigureAwait(false);
            if (IsInternalMaskIfd(entries))
            {
                everyMaskIsUsable &= await AttachMaskAsync(source, (entries, overviewLevels), cancellationToken).ConfigureAwait(false);
                currentOffset = nextIfdOffset;
                continue;
            }

            var context = new LevelParseContext
            {
                Entries = entries,
                IfdOffset = currentOffset,
                LevelIndex = overviewLevels.Count,
                BaseState = baseState,
            };
            overviewLevels.Add(await ParseLevelAsync(source, context, cancellationToken).ConfigureAwait(false));
            currentOffset = nextIfdOffset;
        }

        if (!everyMaskIsUsable && overviewLevels.Count > 0)
        {
            overviewLevels[0] = overviewLevels[0] with { Mask = CogLevelMask.Unusable };
        }

        return BuildMetadata(baseState, overviewLevels);
    }

    private static async Task<(IfdEntry[] Entries, long NextIfdOffset)> ReadIfdAsync(
        HeaderSliceReader source,
        long ifdOffset,
        CancellationToken cancellationToken)
    {
        var estimatedSize = source.Parser.CalculateIfdReadSize(EstimatedIfdEntries);
        var ifdData = await source.ReadExactAsync(ifdOffset, estimatedSize, cancellationToken).ConfigureAwait(false);
        var declaredEntryCount = source.Parser.ReadIfdEntryCount(ifdData.Span);
        if (declaredEntryCount is > EstimatedIfdEntries and <= TiffIfdParser.MaxIfdEntryCount)
        {
            var exactSize = source.Parser.CalculateIfdReadSize(declaredEntryCount);
            ifdData = await source.ReadExactAsync(ifdOffset, exactSize, cancellationToken).ConfigureAwait(false);
        }

        return source.Parser.ParseIfd(ifdData.Span);
    }

    private static bool IsInternalMaskIfd(IfdEntry[] entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Tag == TiffConstants.TagNewSubfileType)
            {
                return ((uint)entry.ValueOrOffset & TiffConstants.SubfileTypeMaskBit) != 0;
            }
        }

        return false;
    }

    // False unless the mask follows an image of the same size and tile layout and holds one bit per pixel.
    private static async Task<bool> AttachMaskAsync(
        HeaderSliceReader source,
        (IfdEntry[] Entries, List<CogOverviewLevel> Levels) target,
        CancellationToken cancellationToken)
    {
        var mask = new IfdLevelState();
        foreach (var entry in target.Entries)
        {
            ApplyLevelScalarEntry(entry, mask);
        }

        var index = target.Levels.FindIndex(level => level.Mask is null
            && (level.Width, level.Height) == (mask.Width, mask.Height)
            && (level.TileWidth, level.TileHeight) == (mask.TileWidth, mask.TileHeight));
        var isOneBit = target.Entries.All(static entry => entry.Tag != TiffConstants.TagBitsPerSample || (ushort)entry.ValueOrOffset == 1);
        if (index < 0 || !isOneBit)
        {
            return false;
        }

        var (offsets, byteCounts) = await ReadTileIndexAsync(source, mask, cancellationToken).ConfigureAwait(false);
        target.Levels[index] = target.Levels[index] with
        {
            Mask = new CogLevelMask(offsets, byteCounts, TiffConstants.GetCompressionName(mask.Compression)),
        };
        return true;
    }

    private static async Task<CogOverviewLevel> ParseLevelAsync(
        HeaderSliceReader source,
        LevelParseContext context,
        CancellationToken cancellationToken)
    {
        var levelState = new IfdLevelState();
        await ApplyLevelEntriesAsync(source, (context, levelState), cancellationToken).ConfigureAwait(false);

        if (context.LevelIndex == 0)
        {
            FinalizeBaseImage(context.BaseState, levelState);
        }

        var (tileOffsets, tileByteCounts) = await ReadTileIndexAsync(source, levelState, cancellationToken).ConfigureAwait(false);
        return new CogOverviewLevel(
            context.LevelIndex,
            levelState.Width,
            levelState.Height,
            context.IfdOffset,
            tileOffsets,
            tileByteCounts,
            levelState.JpegTables,
            levelState.Predictor)
        {
            TileWidth = levelState.TileWidth,
            TileHeight = levelState.TileHeight,
            Compression = TiffConstants.GetCompressionName(levelState.Compression),
        };
    }

    private static async Task ApplyLevelEntriesAsync(
        HeaderSliceReader source,
        (LevelParseContext Context, IfdLevelState State) level,
        CancellationToken cancellationToken)
    {
        var (context, levelState) = level;
        foreach (var entry in context.Entries)
        {
            if (context.LevelIndex == 0)
            {
                var target = new BaseLevelEntry { Entry = entry, Level = levelState, Base = context.BaseState };
                await ApplyBaseLevelEntryAsync(source, target, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var target = new OverviewLevelEntry { Entry = entry, Level = levelState };
                await ApplyOverviewLevelEntryAsync(source, target, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task ApplyOverviewLevelEntryAsync(
        HeaderSliceReader source,
        OverviewLevelEntry target,
        CancellationToken cancellationToken)
    {
        if (ApplyLevelScalarEntry(target.Entry, target.Level))
        {
            return;
        }

        if (target.Entry.Tag == TiffConstants.TagJpegTables)
        {
            target.Level.JpegTables = await ReadJpegTablesAsync(source, target.Entry, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyBaseLevelEntryAsync(
        HeaderSliceReader source,
        BaseLevelEntry target,
        CancellationToken cancellationToken)
    {
        if (ApplyLevelScalarEntry(target.Entry, target.Level))
        {
            return;
        }

        if (target.Entry.Tag == TiffConstants.TagJpegTables)
        {
            target.Level.JpegTables = await ReadJpegTablesAsync(source, target.Entry, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ApplyBaseSampleEntryAsync(source, new BaseEntryTarget(target.Entry, target.Base), cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool ApplyLevelScalarEntry(IfdEntry entry, IfdLevelState level)
    {
        switch (entry.Tag)
        {
            case TiffConstants.TagImageWidth:
                level.Width = ReadPositiveDimension(entry, "COG file does not contain valid image dimensions.");
                return true;
            case TiffConstants.TagImageLength:
                level.Height = ReadPositiveDimension(entry, "COG file does not contain valid image dimensions.");
                return true;
            case TiffConstants.TagTileWidth:
                level.TileWidth = ReadPositiveDimension(entry, "COG file does not contain valid tile dimensions.");
                return true;
            case TiffConstants.TagTileLength:
                level.TileHeight = ReadPositiveDimension(entry, "COG file does not contain valid tile dimensions.");
                return true;
            case TiffConstants.TagCompression:
                level.Compression = (ushort)entry.ValueOrOffset;
                return true;
            case TiffConstants.TagSamplesPerPixel:
                level.SamplesPerPixel = (ushort)entry.ValueOrOffset;
                return true;
            case TiffConstants.TagPlanarConfiguration:
                level.PlanarConfiguration = (int)entry.ValueOrOffset;
                return true;
            case TiffConstants.TagPredictor:
                level.Predictor = (int)entry.ValueOrOffset;
                return true;
            case TiffConstants.TagTileOffsets:
                level.TileOffsetsEntry = entry;
                return true;
            case TiffConstants.TagTileByteCounts:
                level.TileByteCountsEntry = entry;
                return true;
            default:
                return false;
        }
    }

    private static async Task ApplyBaseSampleEntryAsync(
        HeaderSliceReader source,
        BaseEntryTarget target,
        CancellationToken cancellationToken)
    {
        var entry = target.Entry;
        var state = target.Base;
        switch (entry.Tag)
        {
            case TiffConstants.TagPhotometricInterpretation:
                state.PhotometricInterpretation = (int)entry.ValueOrOffset;
                return;
            case TiffConstants.TagGdalNoData:
                state.NoData = await ReadNoDataTagAsync(source, entry, cancellationToken).ConfigureAwait(false);
                return;
            case TiffConstants.TagBitsPerSample when entry.Count >= 1:
                state.BitsPerSample = await ReadUniformBandValueAsync(
                    source, new UniformBandRead(entry, "COG tiles with mixed sample widths are not supported."), cancellationToken)
                    .ConfigureAwait(false);
                return;
            case TiffConstants.TagSampleFormat when entry.Count >= 1:
                state.SampleFormat = (ushort)await ReadUniformBandValueAsync(
                    source, new UniformBandRead(entry, "COG tiles with mixed sample formats are not supported."), cancellationToken)
                    .ConfigureAwait(false);
                return;
            default:
                await ApplyBaseGeoEntryAsync(source, target, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private static async Task ApplyBaseGeoEntryAsync(
        HeaderSliceReader source,
        BaseEntryTarget target,
        CancellationToken cancellationToken)
    {
        var entry = target.Entry;
        var state = target.Base;
        switch (entry.Tag)
        {
            case TiffConstants.TagGeoKeyDirectoryTag:
                (state.Srid, state.RasterType) = await ExtractGeoKeysAsync(source, entry, cancellationToken).ConfigureAwait(false);
                break;
            case TiffConstants.TagModelTiepointTag:
                (state.TiepointI, state.TiepointJ, state.XMin, state.YMax) = await ExtractTiepointAsync(source, entry, cancellationToken).ConfigureAwait(false);
                break;
            case TiffConstants.TagModelPixelScaleTag:
                (state.PixelScaleX, state.PixelScaleY) = await ExtractPixelScaleAsync(source, entry, cancellationToken).ConfigureAwait(false);
                state.HasPixelScale = true;
                break;
            case TiffConstants.TagModelTransformationTag:
                state.ModelTransformation = await ExtractModelTransformationAsync(source, entry, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private static async Task<string> ReadNoDataTagAsync(HeaderSliceReader source, IfdEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Type != TiffConstants.TypeAscii || entry.Count is < 1 or > 128 || (!entry.IsInline && entry.ValueOrOffset < 0))
        {
            throw new InvalidDataException("Invalid COG nodata tag.");
        }

        var noDataBytes = entry.IsInline
            ? source.Parser.ReadInlineIntArray(entry.ValueOrOffset, (int)entry.Count, entry.Type).Select(value => (byte)value).ToArray()
            : (await source.ReadExactAsync(entry.ValueOrOffset, (int)entry.Count, cancellationToken).ConfigureAwait(false)).ToArray();
        return System.Text.Encoding.ASCII.GetString(noDataBytes).TrimEnd('\0');
    }

    private static async Task<int> ReadUniformBandValueAsync(
        HeaderSliceReader source,
        UniformBandRead read,
        CancellationToken cancellationToken)
    {
        var values = await ReadIntArrayFromEntryAsync(source, new BoundedEntryRead(read.Entry, MaxBandArrayElements), cancellationToken)
            .ConfigureAwait(false);
        if (values.Length == 0)
        {
            return 0;
        }

        if (values.Any(value => value != values[0]))
        {
            throw new InvalidDataException(read.MixedErrorMessage);
        }

        return values[0];
    }

    private static void FinalizeBaseImage(BaseImageState state, IfdLevelState level)
    {
        state.Width = level.Width;
        state.Height = level.Height;
        state.BandCount = level.SamplesPerPixel;
        state.TileWidth = level.TileWidth;
        state.TileHeight = level.TileHeight;
        state.Compression = level.Compression;
        state.Predictor = level.Predictor;
        state.PlanarConfiguration = level.PlanarConfiguration;
        state.PixelType = ClassifyPixelType(state.BitsPerSample, state.SampleFormat);

        ApplyModelTransformation(state);
        ComputeExtent(state);
    }

    private static void ApplyModelTransformation(BaseImageState state)
    {
        if (state.ModelTransformation is not { Length: 16 } matrix)
        {
            return;
        }

        if (matrix.Any(value => !double.IsFinite(value))
            || IsNonZero(matrix[1]) || IsNonZero(matrix[4])
            || IsNonZero(matrix[2]) || IsNonZero(matrix[6])
            || IsNonZero(matrix[12]) || IsNonZero(matrix[13])
            || IsNonZero(matrix[14]) || BitConverter.DoubleToInt64Bits(matrix[15]) != BitConverter.DoubleToInt64Bits(1d)
            || matrix[0] <= 0
            || matrix[5] >= 0)
        {
            throw new InvalidDataException(
                "COG ModelTransformation declares a rotated, sheared, or non-north-up grid, which direct tile serving cannot align safely.");
        }

        state.XMin = matrix[3];
        state.YMax = matrix[7];
        state.PixelScaleX = matrix[0];
        state.PixelScaleY = -matrix[5];
        state.HasPixelScale = true;
    }

    private static void ComputeExtent(BaseImageState state)
    {
        if (state.HasPixelScale && state.Width > 0 && state.Height > 0)
        {
            if (state.ModelTransformation is null)
            {
                state.XMin -= state.TiepointI * state.PixelScaleX;
                state.YMax += state.TiepointJ * state.PixelScaleY;
            }

            if (state.RasterType == 2)
            {
                state.XMin -= state.PixelScaleX / 2d;
                state.YMax += state.PixelScaleY / 2d;
            }

            state.XMax = state.XMin + state.PixelScaleX * state.Width;
            state.YMin = state.YMax - state.PixelScaleY * state.Height;
            if (!double.IsFinite(state.XMin) || !double.IsFinite(state.YMax)
                || !double.IsFinite(state.XMax) || !double.IsFinite(state.YMin)
                || state.PixelScaleX <= 0 || state.PixelScaleY <= 0)
            {
                throw new InvalidDataException("COG georeferencing does not describe a finite north-up grid.");
            }

            return;
        }

        // Without a pixel size nothing places the image, so its extent is its own pixel grid.
        (state.XMin, state.YMin, state.XMax, state.YMax) = (0, 0, state.Width, state.Height);
    }

    private static bool IsNonZero(double value) => (BitConverter.DoubleToInt64Bits(value) & long.MaxValue) != 0;

    private static async Task<(long[] Offsets, int[] ByteCounts)> ReadTileIndexAsync(
        HeaderSliceReader source,
        IfdLevelState level,
        CancellationToken cancellationToken)
    {
        if (!level.TileOffsetsEntry.HasValue || !level.TileByteCountsEntry.HasValue)
        {
            return ([], []);
        }

        var offsetsEntry = level.TileOffsetsEntry.Value;
        var byteCountsEntry = level.TileByteCountsEntry.Value;
        var maxExpectedTiles = ComputeMaxExpectedTileCount(level);
        if (offsetsEntry.Count > maxExpectedTiles || byteCountsEntry.Count > maxExpectedTiles)
        {
            throw new InvalidDataException(
                $"COG tile index declares {Math.Max(offsetsEntry.Count, byteCountsEntry.Count)} entries, exceeding the {maxExpectedTiles} tiles allowed for this IFD.");
        }

        source.ReserveTileIndexEntries(Math.Max(offsetsEntry.Count, byteCountsEntry.Count));

        var maxAllowedEntries = Math.Min(maxExpectedTiles, MaxTotalTileIndexEntries);
        var offsets = await ReadLongArrayFromEntryAsync(source, new BoundedEntryRead(offsetsEntry, maxAllowedEntries), cancellationToken).ConfigureAwait(false);
        var byteCounts = await ReadIntArrayFromEntryAsync(source, new BoundedEntryRead(byteCountsEntry, maxAllowedEntries), cancellationToken).ConfigureAwait(false);
        return (offsets, byteCounts);
    }

    private static CogMetadata BuildMetadata(BaseImageState state, List<CogOverviewLevel> overviewLevels)
    {
        if (state.Width == 0 || state.Height == 0)
        {
            throw new InvalidDataException("COG file does not contain valid image dimensions.");
        }

        return new CogMetadata(
            state.Width,
            state.Height,
            state.BandCount,
            state.PixelType,
            state.Srid,
            TiffConstants.GetCompressionName(state.Compression),
            state.TileWidth,
            state.TileHeight,
            overviewLevels.ToArray(),
            new RasterExtent { XMin = state.XMin, YMin = state.YMin, XMax = state.XMax, YMax = state.YMax, Srid = state.Srid },
            state.BitsPerSample,
            state.Predictor,
            state.IsLittleEndian,
            state.PhotometricInterpretation,
            state.PlanarConfiguration,
            state.NoData);
    }

    private static async Task<long[]> ReadLongArrayFromEntryAsync(
        HeaderSliceReader source,
        BoundedEntryRead read,
        CancellationToken ct)
    {
        var (entry, maxElements) = read;
        if (entry.Count is <= 0 || entry.Count > maxElements)
        {
            throw new InvalidDataException(
                $"TIFF IFD entry (tag {entry.Tag}) declares {entry.Count} values, outside the supported range of 1-{maxElements}.");
        }

        if (entry.IsInline)
        {
            return entry.Count == 1
                ? [entry.ValueOrOffset]
                : source.Parser.ReadInlineLongArray(entry.ValueOrOffset, (int)entry.Count, entry.Type);
        }

        var totalBytes = GetValidatedExternalArrayByteCount(entry, maxElements);
        var data = await source.ReadExactAsync(entry.ValueOrOffset, totalBytes, ct).ConfigureAwait(false);
        return source.Parser.ReadLongArray(data.Span, (int)entry.Count, entry.Type);
    }

    private static async Task<int[]> ReadIntArrayFromEntryAsync(
        HeaderSliceReader source,
        BoundedEntryRead read,
        CancellationToken ct)
    {
        var (entry, maxElements) = read;
        if (entry.Count is <= 0 || entry.Count > maxElements)
        {
            throw new InvalidDataException(
                $"TIFF IFD entry (tag {entry.Tag}) declares {entry.Count} values, outside the supported range of 1-{maxElements}.");
        }

        if (entry.IsInline)
        {
            return entry.Count == 1
                ? [(int)entry.ValueOrOffset]
                : source.Parser.ReadInlineIntArray(entry.ValueOrOffset, (int)entry.Count, entry.Type);
        }

        var totalBytes = GetValidatedExternalArrayByteCount(entry, maxElements);
        var data = await source.ReadExactAsync(entry.ValueOrOffset, totalBytes, ct).ConfigureAwait(false);
        return source.Parser.ReadIntArray(data.Span, (int)entry.Count, entry.Type);
    }

    private static async Task<byte[]> ReadJpegTablesAsync(
        HeaderSliceReader source,
        IfdEntry entry,
        CancellationToken ct)
    {
        if (entry.Type is not (TiffConstants.TypeUndefined or TiffConstants.TypeByte)
            || entry.Count is < 4 or > JpegTileAssembler.MaxJpegTablesBytes
            || (!entry.IsInline && entry.ValueOrOffset < 0))
        {
            throw new InvalidDataException(
                $"COG JPEGTables must hold 4-{JpegTileAssembler.MaxJpegTablesBytes} UNDEFINED bytes.");
        }

        var tables = entry.IsInline
            ? source.Parser.ReadInlineIntArray(entry.ValueOrOffset, (int)entry.Count, entry.Type).Select(value => (byte)value).ToArray()
            : (await source.ReadExactAsync(entry.ValueOrOffset, (int)entry.Count, ct).ConfigureAwait(false)).ToArray();
        if (tables.Length != entry.Count || !JpegTileAssembler.IsValidTables(tables))
        {
            throw new InvalidDataException("COG JPEGTables is not a well-formed tables-only JPEG stream.");
        }

        return tables;
    }

    private static async Task<(int Srid, int RasterType)> ExtractGeoKeysAsync(
        HeaderSliceReader source,
        IfdEntry entry,
        CancellationToken ct)
    {
        if (entry.Count < 4 || entry.IsInline)
        {
            return (0, 1);
        }

        if (entry.Type != TiffConstants.TypeShort)
        {
            throw new InvalidDataException("COG GeoKeyDirectoryTag must use TIFF SHORT values.");
        }

        var totalBytes = GetValidatedExternalArrayByteCount(entry, MaxGeoKeyDirectoryElements);
        var geoKeyData = await source.ReadExactAsync(entry.ValueOrOffset, totalBytes, ct).ConfigureAwait(false);
        if (geoKeyData.Length < 8)
        {
            throw new InvalidDataException("COG GeoKeyDirectoryTag data is truncated.");
        }

        return ParseGeoKeyDirectory(geoKeyData.Span, source.Parser.IsLittleEndian);
    }

    private static (int Srid, int RasterType) ParseGeoKeyDirectory(ReadOnlySpan<byte> geoKeyData, bool isLittleEndian)
    {
        var numKeys = ReadUInt16(geoKeyData, 6, isLittleEndian);
        var state = new GeoKeyState();

        for (var i = 0; i < numKeys; i++)
        {
            var keyOffset = 8 + i * 8;
            if (keyOffset + 8 > geoKeyData.Length)
            {
                break;
            }

            if (ReadUInt16(geoKeyData, keyOffset + 2, isLittleEndian) != 0)
            {
                continue;
            }

            var keyId = ReadUInt16(geoKeyData, keyOffset, isLittleEndian);
            var value = ReadUInt16(geoKeyData, keyOffset + 6, isLittleEndian);
            state = ApplyGeoKey(state, keyId, value);
        }

        // Prefer projected CRS when present; never fall back to GeographicTypeGeoKey for
        // user-defined projected CRSs (32767) or projected model types (GTModelTypeGeoKey == 1).
        var resolvedSrid = state.ProjectedSrid > 0
            ? state.ProjectedSrid
            : state.HasCustomProjectedCrs || state.IsProjectedModel ? 0 : state.GeographicSrid;
        return (resolvedSrid, state.RasterType);
    }

    private static GeoKeyState ApplyGeoKey(GeoKeyState state, ushort keyId, ushort value) => keyId switch
    {
        TiffConstants.GeoKeyModelTypeGeoKey when value == TiffConstants.ModelTypeProjected
            => state with { IsProjectedModel = true },
        TiffConstants.GeoKeyProjectedCSTypeGeoKey when value == TiffConstants.GeoKeyUserDefined
            => state with { HasCustomProjectedCrs = true },
        TiffConstants.GeoKeyProjectedCSTypeGeoKey when value != 0
            => state with { ProjectedSrid = value },
        TiffConstants.GeoKeyGeographicTypeGeoKey when value != 0 && value != TiffConstants.GeoKeyUserDefined
            => state with { GeographicSrid = value },
        TiffConstants.GeoKeyRasterTypeGeoKey when value != 0 && value != TiffConstants.GeoKeyUserDefined
            => state with { RasterType = value },
        _ => state
    };

    private static async Task<(double I, double J, double X, double Y)> ExtractTiepointAsync(
        HeaderSliceReader source,
        IfdEntry entry,
        CancellationToken ct)
    {
        if (entry.Count < 6 || entry.Type != TiffConstants.TypeDouble)
        {
            return (0, 0, 0, 0);
        }

        if (entry.IsInline || entry.ValueOrOffset < 0 || entry.Count > MaxTiepointElements)
        {
            throw new InvalidDataException(
                $"COG ModelTiepointTag declares {entry.Count} DOUBLE values, outside the supported range of 6-{MaxTiepointElements}.");
        }

        var data = (await source.ReadExactAsync(entry.ValueOrOffset, 6 * sizeof(double), ct).ConfigureAwait(false)).Span;
        if (data.Length < 40)
        {
            throw new InvalidDataException("COG ModelTiepointTag data is truncated.");
        }

        var isLittleEndian = source.Parser.IsLittleEndian;
        return (
            ReadDouble(data, 0, isLittleEndian),
            ReadDouble(data, 8, isLittleEndian),
            ReadDouble(data, 24, isLittleEndian),
            ReadDouble(data, 32, isLittleEndian));
    }

    private static async Task<double[]?> ExtractModelTransformationAsync(
        HeaderSliceReader source,
        IfdEntry entry,
        CancellationToken ct)
    {
        if (entry.Count != 16 || entry.Type != TiffConstants.TypeDouble || entry.IsInline)
        {
            throw new InvalidDataException(
                "COG ModelTransformationTag must contain sixteen external DOUBLE values.");
        }

        var totalBytes = GetValidatedExternalArrayByteCount(entry, 16);
        var data = (await source.ReadExactAsync(entry.ValueOrOffset, totalBytes, ct).ConfigureAwait(false)).Span;
        if (data.Length < 16 * sizeof(double))
        {
            throw new InvalidDataException("COG ModelTransformationTag data is truncated.");
        }

        var values = new double[16];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = ReadDouble(data, i * sizeof(double), source.Parser.IsLittleEndian);
        }

        return values;
    }

    private static async Task<(double ScaleX, double ScaleY)> ExtractPixelScaleAsync(
        HeaderSliceReader source,
        IfdEntry entry,
        CancellationToken ct)
    {
        if (entry.Count < 3 || entry.Type != TiffConstants.TypeDouble)
        {
            return (1, 1);
        }

        if (entry.IsInline || entry.Count != 3)
        {
            throw new InvalidDataException("COG ModelPixelScaleTag must contain exactly 3 external DOUBLE values.");
        }

        var totalBytes = GetValidatedExternalArrayByteCount(entry, 3);
        var data = (await source.ReadExactAsync(entry.ValueOrOffset, totalBytes, ct).ConfigureAwait(false)).Span;
        if (data.Length < 16)
        {
            throw new InvalidDataException("COG ModelPixelScaleTag data is truncated.");
        }

        return (
            ReadDouble(data, 0, source.Parser.IsLittleEndian),
            ReadDouble(data, 8, source.Parser.IsLittleEndian));
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset, bool isLittleEndian)
        => isLittleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset))
            : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset));

    private static double ReadDouble(ReadOnlySpan<byte> data, int offset, bool isLittleEndian)
        => isLittleEndian
            ? BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(offset))
            : BinaryPrimitives.ReadDoubleBigEndian(data.Slice(offset));

    private static string ClassifyPixelType(int bitsPerSample, ushort sampleFormat)
    {
        var prefix = sampleFormat switch
        {
            TiffConstants.SampleFormatFloat => "float",
            TiffConstants.SampleFormatSigned => "int",
            TiffConstants.SampleFormatUnsigned => "uint",
            _ => throw new InvalidDataException("COG SampleFormat must be unsigned integer, signed integer, or IEEE floating point; complex and undefined samples are unsupported.")
        };
        return $"{prefix}{bitsPerSample}";
    }

    private sealed class BaseImageState
    {
        public bool IsLittleEndian;
        public int Width;
        public int Height;
        public int BandCount = 1;
        public int TileWidth = 256;
        public int TileHeight = 256;
        public ushort Compression = TiffConstants.CompressionNone;
        public int BitsPerSample = 8;
        public int Predictor = TilePixelLayout.PredictorNone;
        public ushort SampleFormat = TiffConstants.SampleFormatUnsigned;
        public string PixelType = "uint8";
        public int Srid;
        public double XMin;
        public double YMin;
        public double XMax;
        public double YMax;
        public double PixelScaleX;
        public double PixelScaleY;
        public bool HasPixelScale;
        public double[]? ModelTransformation;
        public double TiepointI;
        public double TiepointJ;
        public int RasterType = 1;
        public int PhotometricInterpretation = 1;
        public int PlanarConfiguration = 1;
        public string? NoData;
    }

    private sealed class IfdLevelState
    {
        public int Width;
        public int Height;
        public int TileWidth = 256;
        public int TileHeight = 256;
        public ushort Compression = TiffConstants.CompressionNone;
        public ushort SamplesPerPixel = 1;
        public int PlanarConfiguration = 1;
        public int Predictor = TilePixelLayout.PredictorNone;
        public IfdEntry? TileOffsetsEntry;
        public IfdEntry? TileByteCountsEntry;
        public byte[]? JpegTables;
    }

    private sealed class LevelParseContext
    {
        public required IfdEntry[] Entries { get; init; }

        public required long IfdOffset { get; init; }

        public required int LevelIndex { get; init; }

        public required BaseImageState BaseState { get; init; }
    }

    private readonly record struct OverviewLevelEntry
    {
        public required IfdEntry Entry { get; init; }

        public required IfdLevelState Level { get; init; }
    }

    private readonly record struct BaseLevelEntry
    {
        public required IfdEntry Entry { get; init; }

        public required IfdLevelState Level { get; init; }

        public required BaseImageState Base { get; init; }
    }

    private readonly record struct BaseEntryTarget(IfdEntry Entry, BaseImageState Base);

    private readonly record struct UniformBandRead(IfdEntry Entry, string MixedErrorMessage);

    private readonly record struct GeoKeyState
    {
        public int GeographicSrid { get; init; }

        public int ProjectedSrid { get; init; }

        public bool HasCustomProjectedCrs { get; init; }

        public bool IsProjectedModel { get; init; }

        public int RasterType { get; init; }

        public GeoKeyState()
        {
            RasterType = 1;
        }
    }
}
