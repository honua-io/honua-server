// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.PointCloud;

public static partial class LasPointCloudReader
{
    private enum HeaderReadMode
    {
        UncompressedOnly,
        AllowCompressed
    }

    public static LasHeader ReadSourceHeader(ReadOnlySpan<byte> source)
        => ParseHeader(source, HeaderReadMode.AllowCompressed);

    private const int PublicHeaderMinLength = 227; // LAS 1.2 public header size.
    private const ulong PointsPerCancellationCheck = 65_536;
    private const int LegacyClassificationBits = 0x1F;

    public static LasHeader ReadHeader(ReadOnlySpan<byte> source)
        => ParseHeader(source, HeaderReadMode.UncompressedOnly);

    private static LasHeader ParseHeader(ReadOnlySpan<byte> source, HeaderReadMode mode)
    {
        if (source.Length < PublicHeaderMinLength)
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS file is shorter than the minimum public header block.");
        }

        if (!LasPublicHeader.TryRead(source, out var publicHeader))
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS signature 'LASF' not found; the file is not a LAS point cloud.");
        }

        var versionMajor = publicHeader.VersionMajor;
        var versionMinor = publicHeader.VersionMinor;

        var headerSize = publicHeader.HeaderSize;
        var offsetToPointData = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(96, 4));
        if (headerSize < PublicHeaderMinLength || offsetToPointData < headerSize)
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS header size or point data offset is invalid.");
        }

        // Bit 7 (0x80) of the point data record format byte is the LAZ
        // compression flag set by laszip. The pure-managed reader does not decode
        // the arithmetic-coded chunk table; LAZ/COPC decompression is handled
        // out-of-process by the heavyweight worker's `pcloud.translate` job
        // (PDAL), which emits uncompressed LAS that flows back through this
        // same reader. So a compressed buffer reaching the managed reader directly
        // is rejected with a stable code the caller maps to the worker route.
        var isCompressed = publicHeader.IsCompressed;
        if (isCompressed && mode == HeaderReadMode.UncompressedOnly)
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAZ/COPC-compressed point clouds must be decompressed by the point-cloud worker " +
                "(pcloud.translate) before managed tiling; this reader accepts uncompressed LAS only.");
        }

        var pointFormat = publicHeader.PointFormat;
        if (!IsSupportedFormat(pointFormat))
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.UnsupportedGeometryType,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "LAS point data record format {0} is not supported.",
                    pointFormat));
        }

        var pointRecordLength = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(105, 2));

        // Legacy 32-bit point count (LAS <=1.3). LAS 1.4 also carries a 64-bit
        // count at offset 247 which supersedes the legacy field when non-zero.
        ulong pointCount = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(107, 4));
        if (versionMajor == 1 && versionMinor >= 4 && source.Length >= 255)
        {
            var extended = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(247, 8));
            if (extended != 0)
            {
                pointCount = extended;
            }
        }

        if (pointRecordLength < MinRecordLength(pointFormat))
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS point record length is smaller than the declared point format requires.");
        }

        return BuildHeader(source, publicHeader, pointCount);
    }

    private readonly record struct AxisTriple(double X, double Y, double Z);

    private static LasHeader BuildHeader(
        ReadOnlySpan<byte> source,
        LasPublicHeader publicHeader,
        ulong pointCount)
    {
        var scale = ReadFiniteTriple(source, 131);
        var offset = ReadFiniteTriple(source, 155);
        var (minX, maxX) = ReadFiniteRange(source, 179);
        var (minY, maxY) = ReadFiniteRange(source, 195);
        var (minZ, maxZ) = ReadFiniteRange(source, 211);

        return new LasHeader
        {
            VersionMajor = publicHeader.VersionMajor,
            VersionMinor = publicHeader.VersionMinor,
            PointDataRecordFormat = publicHeader.PointFormat,
            PointRecordLength = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(105, 2)),
            OffsetToPointData = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(96, 4)),
            PointCount = pointCount,
            HeaderSize = publicHeader.HeaderSize,
            ScaleX = scale.X,
            ScaleY = scale.Y,
            ScaleZ = scale.Z,
            OffsetXValue = offset.X,
            OffsetYValue = offset.Y,
            OffsetZValue = offset.Z,
            MinX = minX,
            MinY = minY,
            MinZ = minZ,
            MaxX = maxX,
            MaxY = maxY,
            MaxZ = maxZ
        };
    }

    private static AxisTriple ReadFiniteTriple(ReadOnlySpan<byte> source, int offset)
    {
        var x = BinaryPrimitives.ReadDoubleLittleEndian(source.Slice(offset, 8));
        var y = BinaryPrimitives.ReadDoubleLittleEndian(source.Slice(offset + 8, 8));
        var z = BinaryPrimitives.ReadDoubleLittleEndian(source.Slice(offset + 16, 8));
        EnsureFiniteHeaderMetrics([x, y, z]);
        return new AxisTriple(x, y, z);
    }

    private static (double Min, double Max) ReadFiniteRange(ReadOnlySpan<byte> source, int maxOffset)
    {
        var max = BinaryPrimitives.ReadDoubleLittleEndian(source.Slice(maxOffset, 8));
        var min = BinaryPrimitives.ReadDoubleLittleEndian(source.Slice(maxOffset + 8, 8));
        EnsureFiniteHeaderMetrics([min, max]);
        return (min, max);
    }

    private static void EnsureFiniteHeaderMetrics(ReadOnlySpan<double> values)
    {
        foreach (var value in values)
        {
            if (!double.IsFinite(value))
            {
                throw new LasFormatException(
                    SceneGenerationErrorCodes.ModelAssetInvalid,
                    "LAS header scale, offset, and bounding coordinates must be finite.");
            }
        }
    }

    public static IEnumerable<LasPoint> ReadPoints(byte[] source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var header = ReadHeader(source);
        return ReadPoints(source, header);
    }

    public static IEnumerable<LasPoint> ReadPoints(
        byte[] source,
        LasHeader header,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(header);

        var recordLength = header.PointRecordLength;
        var format = header.PointDataRecordFormat;

        // This overload is public and trusts a caller-supplied header (unlike the
        // byte[]-only path, where ReadHeader enforces the per-format minimum). A
        // record length below the per-format minimum (in particular 0) would skip
        // the per-record overflow guard below, leave requiredBytes at 0, pass the
        // truncation check, and then throw a raw ArgumentOutOfRangeException from
        // record.Slice(0, 4) on a too-short span. Reject it up front with the
        // stable LasFormatException contract.
        if (recordLength < MinRecordLength(format))
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS point record length is too small to hold a point record.");
        }

        var hasColor = FormatHasColor(format);
        var hasIntensity = true; // every supported format carries intensity.
        var colorOffset = ColorByteOffset(format);
        var classificationOffset = ClassificationByteOffset(format);
        var classificationMask = ClassificationMask(format);

        // Validate header-derived offsets and the full point-record window using
        // long/ulong math BEFORE narrowing to int so attacker-controlled header
        // values surface the stable LasFormatException instead of letting a
        // checked-cast OverflowException or AsSpan ArgumentOutOfRangeException
        // escape. OffsetToPointData is a uint32 read straight from the file
        // header and can exceed int.MaxValue; PointCount is a uint64.
        long sourceLength = source.Length;
        long startOffset = header.OffsetToPointData;
        if (startOffset > sourceLength)
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS point data offset lies beyond the end of the file.");
        }

        // Bound the declared point count by the bytes actually present BEFORE
        // computing requiredBytes. PointCount is an attacker-controlled uint64
        // and recordLength an attacker-controlled uint16, so a naive
        // PointCount * recordLength multiply can overflow ulong and wrap small,
        // bypassing the truncation guard below and admitting a 2^63-iteration
        // loop / a raw AsSpan ArgumentOutOfRangeException. Dividing the available
        // byte window by recordLength yields the maximum number of records the
        // file can hold and cannot overflow, so this rejects oversized counts
        // with the stable LasFormatException first.
        if (recordLength != 0 &&
            header.PointCount > (ulong)(sourceLength - startOffset) / (ulong)recordLength)
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS declared point count exceeds the available data.");
        }

        // Total bytes required for all declared point records. The bound above
        // guarantees this product fits within the source window, so the multiply
        // cannot overflow.
        ulong requiredBytes = header.PointCount * (ulong)recordLength;
        if ((ulong)startOffset + requiredBytes > (ulong)sourceLength)
        {
            throw new LasFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "LAS point data is truncated relative to the declared point count.");
        }

        var start = (int)startOffset;
        for (ulong i = 0; i < header.PointCount; i++)
        {
            if (i % PointsPerCancellationCheck == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            // The aggregate window was validated above, so each record's offset
            // fits in int and lies fully within the source buffer.
            var recordStart = start + (int)(i * (ulong)recordLength);
            var record = source.AsSpan(recordStart, recordLength);

            var xi = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(0, 4));
            var yi = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(4, 4));
            var zi = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(8, 4));

            var x = xi * header.ScaleX + header.OffsetXValue;
            var y = yi * header.ScaleY + header.OffsetYValue;
            var z = zi * header.ScaleZ + header.OffsetZValue;

            var intensity = hasIntensity
                ? BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(12, 2))
                : (ushort)0;

            var classification = (byte)(record[classificationOffset] & classificationMask);

            ushort r = 0, g = 0, b = 0;
            if (hasColor)
            {
                r = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(colorOffset, 2));
                g = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(colorOffset + 2, 2));
                b = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(colorOffset + 4, 2));
            }

            yield return new LasPoint(x, y, z, intensity, classification, hasColor, r, g, b);
        }
    }

    private static bool IsSupportedFormat(byte format) => format is 0 or 1 or 2 or 3 or 6 or 7 or 8;

    private static bool FormatHasColor(byte format) => format is 2 or 3 or 7 or 8;

    private static int MinRecordLength(byte format) => format switch
    {
        0 => 20,
        1 => 28,
        2 => 26,
        3 => 34,
        6 => 30,
        7 => 36,
        8 => 38,
        _ => int.MaxValue
    };

    private static int ClassificationByteOffset(byte format) => format >= 6 ? 16 : 15;

    // Formats 0-5 share the classification byte with the synthetic, key-point and withheld flags in bits 5-7.
    private static int ClassificationMask(byte format) => format >= 6 ? byte.MaxValue : LegacyClassificationBits;

    private static int ColorByteOffset(byte format) => format switch
    {
        2 => 20, // base record (20 bytes) + RGB.
        3 => 28, // base + GPS time (8) + RGB.
        7 => 30, // extended base (30 bytes) + RGB.
        8 => 30, // extended base + RGB (+ NIR after).
        _ => -1
    };
}

public sealed class LasFormatException : Exception
{
    public LasFormatException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
