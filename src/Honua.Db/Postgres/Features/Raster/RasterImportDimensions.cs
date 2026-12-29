// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

// The pixel size a file declares in its header, read before PostGIS decodes it. Direct import holds the
// whole decoded raster in one transaction, so a raster past the ceiling is refused up front rather than
// running until the statement times out.
internal static class RasterImportDimensions
{
    internal const int MaxDirectImportSide = 4096;
    internal const long MaxDirectImportPixels = (long)MaxDirectImportSide * MaxDirectImportSide;

    private const int PngHeaderLength = 24;
    private const byte JpegMarkerPrefix = 0xFF;

    internal readonly record struct PixelSize(long Width, long Height)
    {
        public long Pixels => Width <= 0 || Height <= 0
            ? 0
            : Width > long.MaxValue / Height
                ? long.MaxValue
                : Width * Height;
    }

    public static RasterImportRefusal? FindRefusal(ReadOnlySpan<byte> file, SupportedRasterFormat format)
    {
        if (Read(file, format) is not { } size)
        {
            return null;
        }

        if (size.Width <= 0 || size.Height <= 0)
        {
            return new RasterImportRefusal(
                $"Raster declares invalid dimensions ({size.Width} x {size.Height}).",
                RasterImportFailureKind.TooLarge);
        }

        if (size.Width <= MaxDirectImportPixels / size.Height)
        {
            return null;
        }

        var limit = MaxDirectImportPixels.ToString("N0", CultureInfo.InvariantCulture);
        return new RasterImportRefusal(
            $"Raster is {size.Width} x {size.Height} pixels; direct import accepts at most {limit} pixels " +
            $"({MaxDirectImportSide} x {MaxDirectImportSide}). Store larger rasters as a Cloud Optimized GeoTIFF " +
            "in object storage and register them as a cloud raster (/api/v1/admin/cloud-rasters).",
            RasterImportFailureKind.TooLarge);
    }

    internal static PixelSize? Read(ReadOnlySpan<byte> file, SupportedRasterFormat format) => format switch
    {
        SupportedRasterFormat.GeoTiff or SupportedRasterFormat.CloudOptimizedGeoTiff => ReadTiff(file),
        SupportedRasterFormat.PngWorldFile => ReadPng(file),
        SupportedRasterFormat.JpegWorldFile => ReadJpeg(file),
        _ => null,
    };

    // A header that cannot be read here is left to PostGIS, which names the file unreadable.
    private static PixelSize? ReadTiff(ReadOnlySpan<byte> file)
    {
        var entries = ReadTiffEntries(file);
        return ReadTiffScalar(entries, TiffConstants.TagImageWidth) is { } width
            && ReadTiffScalar(entries, TiffConstants.TagImageLength) is { } height
            ? new PixelSize(width, height)
            : null;
    }

    // The first directory's entries, or none when the header cannot be read.
    internal static IfdEntry[] ReadTiffEntries(ReadOnlySpan<byte> file)
    {
        try
        {
            var (parser, firstIfdOffset) = TiffIfdParser.ParseHeader(file);
            return firstIfdOffset <= 0 || firstIfdOffset >= file.Length
                ? []
                : parser.ParseIfd(file[(int)firstIfdOffset..]).Entries;
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }

    internal static long? ReadTiffScalar(IfdEntry[] entries, ushort tag)
    {
        foreach (var entry in entries)
        {
            if (entry.Tag == tag && entry.Count == 1 && entry.IsInline
                && entry.Type is TiffConstants.TypeShort or TiffConstants.TypeLong or TiffConstants.TypeLong8)
            {
                return entry.ValueOrOffset;
            }
        }

        return null;
    }

    private static PixelSize? ReadPng(ReadOnlySpan<byte> file)
        => file.Length < PngHeaderLength
            ? null
            : new PixelSize(
                BinaryPrimitives.ReadUInt32BigEndian(file[16..20]),
                BinaryPrimitives.ReadUInt32BigEndian(file[20..24]));

    // Walks the marker segments to the first start-of-frame, which carries the image height and width.
    private static PixelSize? ReadJpeg(ReadOnlySpan<byte> file)
    {
        var position = 2;
        while (position + 2 <= file.Length && file[position] == JpegMarkerPrefix)
        {
            var marker = file[position + 1];
            var advance = JpegStandaloneAdvance(marker);
            if (advance > 0)
            {
                position += advance;
                continue;
            }

            if (advance < 0)
            {
                return null;
            }

            var segmentLength = ReadJpegSegmentLength(file, position);
            if (segmentLength <= 0)
            {
                return segmentLength < 0 ? new PixelSize(0, 0) : null;
            }

            if (IsStartOfFrame(marker))
            {
                return ReadStartOfFrameSize(file, position);
            }

            position += 2 + segmentLength;
        }

        return null;
    }

    private static int JpegStandaloneAdvance(byte marker) => marker switch
    {
        JpegMarkerPrefix => 1,
        0xD9 or 0xDA => -1,
        0x01 or (>= 0xD0 and <= 0xD8) => 2,
        _ => 0,
    };

    private static int ReadJpegSegmentLength(ReadOnlySpan<byte> file, int position)
    {
        if (position + 4 > file.Length)
        {
            return 0;
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(file.Slice(position + 2, 2));
        return length < 2 ? -1 : length;
    }

    private static PixelSize? ReadStartOfFrameSize(ReadOnlySpan<byte> file, int position)
        => position + 9 <= file.Length
            ? new PixelSize(
                BinaryPrimitives.ReadUInt16BigEndian(file.Slice(position + 7, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(file.Slice(position + 5, 2)))
            : null;

    private static bool IsStartOfFrame(byte marker)
        => marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;
}
