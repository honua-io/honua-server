// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct NativeBlockWindow(double West, double South, double East, double North, int Columns, int Rows, int Srid)
{
    public double CellWidth => (East - West) / Columns;

    public double CellHeight => (North - South) / Rows;
}

// Serves a framed TIFF whose cells coincide with stored native cells by copying block samples,
// so PostGIS neither unions, clips, warps nor encodes them. Every decline returns null and the
// caller runs the general SQL export.
internal sealed class RasterNativeBlockWindow
{
    private const int HeaderBytes = 61;
    private const int MaximumCells = 4_194_304;
    private const double GridTolerance = 1e-6;
    private const double CellSizeTolerance = 1e-9;
    private const byte OutDbFlag = 0x80;
    private const byte HasNoDataFlag = 0x40;
    private const byte AllNoDataFlag = 0x20;
    private const byte SampleTypeMask = 0x0f;

    private readonly string _sql;

    public RasterNativeBlockWindow(string rasterDataTable, string blocksTable)
    {
        _sql = $"""
            WITH source AS MATERIALIZED (
                SELECT rd.id, grid.upperleftx, grid.upperlefty, grid.scalex, grid.scaley, grid.srid
                FROM {rasterDataTable} rd
                CROSS JOIN LATERAL ST_MetaData(rd.raster) AS grid
                WHERE rd.layer_id = @layerId AND rd.id = @rasterId
                  AND grid.srid = @srid AND grid.numbands = 1
                  AND grid.skewx = 0 AND grid.skewy = 0 AND grid.scalex > 0 AND grid.scaley < 0
                  AND abs(@cellWidth - grid.scalex) <= {CellSizeTolerance.ToString(CultureInfo.InvariantCulture)} * grid.scalex
                  AND abs(@cellHeight + grid.scaley) <= {CellSizeTolerance.ToString(CultureInfo.InvariantCulture)} * -grid.scaley
            )
            SELECT s.upperleftx, s.upperlefty, s.scalex, s.scaley, crs.auth_srid, crs.projected,
                   b.band_nodata, ST_AsBinary(b.rast)
            FROM source s
            JOIN LATERAL (
                SELECT r.auth_srid, r.srtext LIKE 'PROJCS%' AS projected
                FROM spatial_ref_sys r
                WHERE r.srid = s.srid AND r.auth_name = 'EPSG' AND r.auth_srid BETWEEN 1 AND 65535
                  AND (r.srtext LIKE 'PROJCS%' OR r.srtext LIKE 'GEOGCS%')
            ) AS crs ON TRUE
            JOIN {blocksTable} b ON b.raster_data_id = s.id AND b.overview_factor = 1
                AND b.extent && ST_MakeEnvelope(@west, @south, @east, @north)
            ORDER BY b.id
            """;
    }

    // The request shape whose framed output is nearest-neighbour native cells in the clip CRS.
    internal static bool IsNativeFramedTiff(RasterQuery query)
        => query.ClipRegion is { Inverted: false, Srid: > 0 } clip
            && (query.OutputSrid is null || query.OutputSrid == clip.Srid)
            && query is
            {
                CoverClipExtent: true, OutputFormat: RasterFormat.TIFF, OutputWidth: > 0, OutputHeight: > 0,
                ResamplingAlgorithm: ResamplingAlgorithm.NearestNeighbor, RenderingClip: null,
                Bands: null or { Length: 0 }, BandArithmetic: null, Terrain: null, Stretch: null, Colormap: null
            };

    internal static NativeBlockWindow? Plan(RasterQuery query)
    {
        if (!IsNativeFramedTiff(query) || query.TiffCompression is not (null or TiffCompression.None))
        {
            return null;
        }

        var columns = query.OutputWidth!.Value;
        var rows = query.OutputHeight!.Value;
        if ((long)columns * rows > MaximumCells)
        {
            return null;
        }

        try
        {
            var clip = new WKBReader().Read(query.ClipRegion!.Value.Geometry);
            var box = clip.EnvelopeInternal;
            return clip.IsRectangle && box.Width > 0 && box.Height > 0
                ? new NativeBlockWindow(box.MinX, box.MinY, box.MaxX, box.MaxY, columns, rows, query.ClipRegion.Value.Srid!.Value)
                : null;
        }
        catch (Exception ex) when (ex is ParseException or ArgumentException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public async Task<RasterResult?> TryExportAsync(
        DbConnection connection, (int LayerId, long RasterId) raster, NativeBlockWindow window, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = _sql;
        command.AddParameter("@layerId", raster.LayerId);
        command.AddParameter("@rasterId", raster.RasterId);
        command.AddParameter("@srid", window.Srid);
        command.AddParameter("@cellWidth", window.CellWidth);
        command.AddParameter("@cellHeight", window.CellHeight);
        command.AddParameter("@west", window.West);
        command.AddParameter("@south", window.South);
        command.AddParameter("@east", window.East);
        command.AddParameter("@north", window.North);

        Canvas? canvas = null;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            canvas ??= Canvas.TryCreate(reader, window);
            var noData = reader.GetFieldValue<double?[]>(6);
            if (canvas is null || !canvas.TryPlace(reader.GetFieldValue<byte[]>(7), noData))
            {
                return null;
            }
        }

        return canvas?.ToResult();
    }

    private sealed class Canvas
    {
        private readonly NativeBlockWindow _window;
        private readonly NativeTiffCrs _crs;
        private readonly (double West, double North, double CellWidth, double CellHeight) _source;
        private readonly long _firstColumn;
        private readonly long _firstRow;
        private byte[]? _pixels;
        private int _sampleType = -1;
        private int _sampleBytes;
        private long _noData;

        private Canvas(NativeBlockWindow window, DbDataReader reader, (long Column, long Row) origin)
        {
            _window = window;
            _source = (reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), -reader.GetDouble(3));
            _crs = new NativeTiffCrs((ushort)reader.GetInt32(4), reader.GetBoolean(5));
            (_firstColumn, _firstRow) = origin;
        }

        public static Canvas? TryCreate(DbDataReader reader, NativeBlockWindow window)
        {
            var column = (window.West - reader.GetDouble(0)) / reader.GetDouble(2);
            var row = (reader.GetDouble(1) - window.North) / -reader.GetDouble(3);
            return TryRound(column, out var firstColumn) && TryRound(row, out var firstRow)
                ? new Canvas(window, reader, (firstColumn, firstRow))
                : null;
        }

        public bool TryPlace(ReadOnlySpan<byte> wkb, double?[] bandNoData)
        {
            if (wkb.Length < HeaderBytes + 1 || wkb[0] is not (0 or 1) || bandNoData is not [{ } declaredNoData])
            {
                return false;
            }

            var block = new BlockHeader(wkb);
            var flags = wkb[HeaderBytes];
            var sampleBytes = SampleBytes(flags & SampleTypeMask);
            if (!block.IsSingleNorthUpBand || sampleBytes == 0 || (flags & (OutDbFlag | HasNoDataFlag)) != HasNoDataFlag
                || wkb.Length != HeaderBytes + 1 + sampleBytes + (long)block.Width * block.Height * sampleBytes
                || !Matches(block.CellWidth, _source.CellWidth) || !Matches(block.CellHeight, _source.CellHeight)
                || !TryRound((block.West - _source.West) / _source.CellWidth, out var column)
                || !TryRound((_source.North - block.North) / _source.CellHeight, out var row))
            {
                return false;
            }

            var noData = ReadSample(wkb.Slice(HeaderBytes + 1, sampleBytes), flags & SampleTypeMask, block.LittleEndian);
            if (Math.Abs(noData - declaredNoData) > GridTolerance || !TryAdoptLayout(flags & SampleTypeMask, sampleBytes, noData))
            {
                return false;
            }

            if ((flags & AllNoDataFlag) == 0)
            {
                Copy(wkb[(HeaderBytes + 1 + sampleBytes)..], block, (column - _firstColumn, row - _firstRow));
            }

            return true;
        }

        public RasterResult? ToResult()
        {
            if (_pixels is null)
            {
                return null;
            }

            var tiff = NativeGeoTiffWriter.Write(new NativeTiffImage
            {
                Columns = _window.Columns,
                Rows = _window.Rows,
                SampleBytes = _sampleBytes,
                Signed = _sampleType is 3 or 5 or 7,
                LittleEndianPixels = _pixels,
                Grid = new NativeTiffGrid(_window.West, _window.North, _window.CellWidth, _window.CellHeight),
                Crs = _crs,
                NoData = _noData.ToString(CultureInfo.InvariantCulture),
            });
            return new RasterResult
            {
                Data = tiff,
                ContentType = RasterFormat.TIFF.ToContentType(),
                Width = _window.Columns,
                Height = _window.Rows,
                Srid = _window.Srid,
                BandCount = 1,
                Extent = new RasterExtent
                {
                    XMin = _window.West, YMin = _window.South, XMax = _window.East, YMax = _window.North, Srid = _window.Srid,
                },
            };
        }

        private bool TryAdoptLayout(int sampleType, int sampleBytes, long noData)
        {
            if (_pixels is not null)
            {
                return sampleType == _sampleType && noData == _noData;
            }

            _sampleType = sampleType;
            _sampleBytes = sampleBytes;
            _noData = noData;
            _pixels = new byte[checked(_window.Columns * _window.Rows * sampleBytes)];
            if (noData != 0)
            {
                Span<byte> sample = stackalloc byte[sizeof(long)];
                BinaryPrimitives.WriteInt64LittleEndian(sample, noData);
                for (var offset = 0; offset < _pixels.Length; offset += sampleBytes)
                {
                    sample[..sampleBytes].CopyTo(_pixels.AsSpan(offset));
                }
            }

            return true;
        }

        private void Copy(ReadOnlySpan<byte> samples, BlockHeader block, (long Column, long Row) offset)
        {
            var firstColumn = Math.Max(0, offset.Column);
            var endColumn = Math.Min(_window.Columns, offset.Column + block.Width);
            var firstRow = Math.Max(0, offset.Row);
            var endRow = Math.Min(_window.Rows, offset.Row + block.Height);
            if (firstColumn >= endColumn)
            {
                return;
            }

            var length = (int)(endColumn - firstColumn) * _sampleBytes;
            for (var row = firstRow; row < endRow; row++)
            {
                var source = samples.Slice((int)(((row - offset.Row) * block.Width + firstColumn - offset.Column) * _sampleBytes), length);
                var target = _pixels!.AsSpan((int)((row * _window.Columns + firstColumn) * _sampleBytes), length);
                source.CopyTo(target);
                if (!block.LittleEndian && _sampleBytes > 1)
                {
                    for (var sample = 0; sample < length; sample += _sampleBytes)
                    {
                        target.Slice(sample, _sampleBytes).Reverse();
                    }
                }
            }
        }

        private static bool Matches(double actual, double expected)
            => Math.Abs(actual - expected) <= CellSizeTolerance * expected;

        private static bool TryRound(double value, out long rounded)
        {
            rounded = 0;
            if (!double.IsFinite(value) || Math.Abs(value) > int.MaxValue)
            {
                return false;
            }

            rounded = (long)Math.Round(value);
            return Math.Abs(value - rounded) <= GridTolerance;
        }

        private static int SampleBytes(int sampleType) => sampleType switch
        {
            3 or 4 => 1,
            5 or 6 => 2,
            7 or 8 => 4,
            _ => 0,
        };

        private static long ReadSample(ReadOnlySpan<byte> sample, int sampleType, bool littleEndian) => sampleType switch
        {
            3 => (sbyte)sample[0],
            4 => sample[0],
            5 => littleEndian ? BinaryPrimitives.ReadInt16LittleEndian(sample) : BinaryPrimitives.ReadInt16BigEndian(sample),
            6 => littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(sample) : BinaryPrimitives.ReadUInt16BigEndian(sample),
            7 => littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(sample) : BinaryPrimitives.ReadInt32BigEndian(sample),
            _ => littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(sample) : BinaryPrimitives.ReadUInt32BigEndian(sample),
        };
    }

    private readonly ref struct BlockHeader
    {
        public BlockHeader(ReadOnlySpan<byte> wkb)
        {
            var little = wkb[0] == 1;
            var version = ReadUInt16(wkb[1..], little);
            var bands = ReadUInt16(wkb[3..], little);
            var skewed = Math.Abs(ReadDouble(wkb[37..], little)) > 0 || Math.Abs(ReadDouble(wkb[45..], little)) > 0;
            LittleEndian = little;
            CellWidth = ReadDouble(wkb[5..], little);
            CellHeight = -ReadDouble(wkb[13..], little);
            West = ReadDouble(wkb[21..], little);
            North = ReadDouble(wkb[29..], little);
            Width = ReadUInt16(wkb[57..], little);
            Height = ReadUInt16(wkb[59..], little);
            var northUp = ReadDouble(wkb[5..], little) > 0 && ReadDouble(wkb[13..], little) < 0;
            IsSingleNorthUpBand = version == 0 && bands == 1 && !skewed && northUp;
        }

        public bool LittleEndian { get; }

        public double CellWidth { get; }

        public double CellHeight { get; }

        public double West { get; }

        public double North { get; }

        public int Width { get; }

        public int Height { get; }

        public bool IsSingleNorthUpBand { get; }

        private static ushort ReadUInt16(ReadOnlySpan<byte> data, bool little)
            => little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);

        private static double ReadDouble(ReadOnlySpan<byte> data, bool little)
            => little ? BinaryPrimitives.ReadDoubleLittleEndian(data) : BinaryPrimitives.ReadDoubleBigEndian(data);
    }
}
