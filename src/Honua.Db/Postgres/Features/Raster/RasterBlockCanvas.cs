// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Data.Common;
using System.Globalization;
using System.Runtime.InteropServices;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

// Samples the source cell under each output cell centre from north-up, single-band integer blocks.
internal sealed class RasterBlockCanvas
{
    private const int HeaderBytes = 61;
    private const double CellSizeTolerance = 1e-9;
    private const double BlockGridTolerance = 1e-6;

    // GDAL and this sampler can pick different cells for a centre on a source cell edge.
    private const double CellEdgeTolerance = 1e-6;
    internal const int MaximumCellIndex = 1_000_000_000;
    private const byte OutDbFlag = 0x80;
    private const byte HasNoDataFlag = 0x40;
    private const byte AllNoDataFlag = 0x20;
    private const byte SampleTypeMask = 0x0f;

    private readonly NativeBlockWindow _window;
    private readonly NativeTiffCrs _crs;
    private readonly (double West, double North, double CellWidth, double CellHeight) _source;
    private readonly int[] _sourceColumns;
    private readonly int[] _sourceRows;
    private readonly bool _contiguousColumns;
    private readonly BilinearRasterWindow? _display;
    private byte[]? _pixels;
    private int _sampleType = -1;
    private int _sampleBytes;
    private long _noData;

    private readonly record struct Grid(int[] Columns, int[] Rows, BilinearRasterWindow? Display = null);

    private RasterBlockCanvas(NativeBlockWindow window, DbDataReader reader, Grid cells)
    {
        _window = window;
        _source = (reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), -reader.GetDouble(3));
        _crs = new NativeTiffCrs { EpsgCode = (ushort)reader.GetInt32(4), IsProjected = reader.GetBoolean(5) };
        (_sourceColumns, _sourceRows, _display) = cells;
        _contiguousColumns = _sourceColumns[^1] - _sourceColumns[0] == _sourceColumns.Length - 1;
    }

    public static RasterBlockCanvas? TryCreate(DbDataReader reader, NativeBlockWindow window)
    {
        if (window.Format == RasterFormat.PNG)
        {
            var display = BilinearRasterWindow.TryCreate(reader, window);
            return display is null ? null : new RasterBlockCanvas(window, reader, new Grid(display.Columns, display.Rows, display));
        }

        var columns = TryMapCells(
            (window.West - reader.GetDouble(0)) / reader.GetDouble(2), window.CellWidth / reader.GetDouble(2), window.Columns);
        var rows = TryMapCells(
            (reader.GetDouble(1) - window.North) / -reader.GetDouble(3), window.CellHeight / -reader.GetDouble(3), window.Rows);
        return columns is null || rows is null ? null : new RasterBlockCanvas(window, reader, new Grid(columns, rows));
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
            || RoundToCell((block.West - _source.West) / _source.CellWidth) is not { } column
            || RoundToCell((_source.North - block.North) / _source.CellHeight) is not { } row)
        {
            return false;
        }

        Span<byte> noDataSample = stackalloc byte[sampleBytes];
        wkb.Slice(HeaderBytes + 1, sampleBytes).CopyTo(noDataSample);
        if (!block.LittleEndian)
        {
            noDataSample.Reverse();
        }

        var noData = ReadLittleEndianSample(noDataSample, flags & SampleTypeMask);
        if (Math.Abs(noData - declaredNoData) > BlockGridTolerance || !TryAdoptLayout(flags & SampleTypeMask, sampleBytes, noData))
        {
            return false;
        }

        if ((flags & AllNoDataFlag) == 0)
        {
            Sample(wkb[(HeaderBytes + 1 + sampleBytes)..], block, (column, row));
        }

        return true;
    }

    public RasterResult ToResult(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_pixels is null)
        {
            throw new InvalidOperationException("A raster block must be placed before encoding.");
        }

        var data = _display is null
            ? EncodeTiff(_pixels)
            : _display.Encode(_pixels, (_sampleType, _noData), cancellationToken);
        return new RasterResult
        {
            Data = data,
            ContentType = _window.Format.ToContentType(),
            Width = _window.Columns,
            Height = _window.Rows,
            Srid = _window.Srid,
            BandCount = _display is null ? 1 : 2,
            Extent = WindowExtent(),
        };
    }

    private byte[] EncodeTiff(byte[] pixels)
        => NativeGeoTiffWriter.Write(new NativeTiffImage
        {
            Columns = _window.Columns,
            Rows = _window.Rows,
            SampleBytes = _sampleBytes,
            Signed = _sampleType is 3 or 5 or 7,
            LittleEndianPixels = pixels,
            Grid = new NativeTiffGrid
            {
                West = _window.West,
                North = _window.North,
                CellWidth = _window.CellWidth,
                CellHeight = _window.CellHeight,
            },
            Crs = _crs,
            NoData = _noData.ToString(CultureInfo.InvariantCulture),
        });

    private RasterExtent WindowExtent()
        => new()
        {
            XMin = _window.West,
            YMin = _window.South,
            XMax = _window.East,
            YMax = _window.North,
            Srid = _window.Srid,
        };

    // Source cell index under each output cell centre, or null when a centre lies on a cell edge.
    private static int[]? TryMapCells(double first, double step, int count)
    {
        var cells = new int[count];
        for (var index = 0; index < count; index++)
        {
            var position = first + (index + 0.5) * step;
            var cell = Math.Floor(position);
            var offset = position - cell;
            if (!double.IsFinite(position) || Math.Abs(position) > MaximumCellIndex
                || offset < CellEdgeTolerance || offset > 1 - CellEdgeTolerance)
            {
                return null;
            }

            cells[index] = (int)cell;
        }

        return cells;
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
        _pixels = new byte[checked(_sourceColumns.Length * _sourceRows.Length * sampleBytes)];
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

    private void Sample(ReadOnlySpan<byte> samples, BlockHeader block, (long Column, long Row) origin)
    {
        var (firstColumn, endColumn) = OutputRange(_sourceColumns, origin.Column, block.Width);
        var (firstRow, endRow) = OutputRange(_sourceRows, origin.Row, block.Height);
        if (firstColumn >= endColumn)
        {
            return;
        }

        var pixels = _pixels!;
        var blockColumns = new int[endColumn - firstColumn];
        for (var index = 0; index < blockColumns.Length; index++)
        {
            blockColumns[index] = _sourceColumns[firstColumn + index] - (int)origin.Column;
        }

        var rowBytes = _sourceColumns.Length * _sampleBytes;
        var segment = (endColumn - firstColumn) * _sampleBytes;
        for (var row = firstRow; row < endRow; row++)
        {
            var target = pixels.AsSpan(row * rowBytes + firstColumn * _sampleBytes, segment);
            if (row > firstRow && _sourceRows[row] == _sourceRows[row - 1])
            {
                pixels.AsSpan((row - 1) * rowBytes + firstColumn * _sampleBytes, segment).CopyTo(target);
                continue;
            }

            var source = samples.Slice((int)(_sourceRows[row] - origin.Row) * block.Width * _sampleBytes, block.Width * _sampleBytes);
            FillRow(source, target, blockColumns);
            if (!block.LittleEndian && _sampleBytes > 1)
            {
                for (var sample = 0; sample < segment; sample += _sampleBytes)
                {
                    target.Slice(sample, _sampleBytes).Reverse();
                }
            }
        }
    }

    private void FillRow(ReadOnlySpan<byte> source, Span<byte> target, ReadOnlySpan<int> columns)
    {
        if (_contiguousColumns)
        {
            source.Slice(columns[0] * _sampleBytes, target.Length).CopyTo(target);
        }
        else if (_sampleBytes == sizeof(ushort))
        {
            Gather(MemoryMarshal.Cast<byte, ushort>(source), MemoryMarshal.Cast<byte, ushort>(target), columns);
        }
        else if (_sampleBytes == sizeof(uint))
        {
            Gather(MemoryMarshal.Cast<byte, uint>(source), MemoryMarshal.Cast<byte, uint>(target), columns);
        }
        else
        {
            Gather(source, target, columns);
        }
    }

    private static void Gather<T>(ReadOnlySpan<T> source, Span<T> target, ReadOnlySpan<int> columns)
    {
        for (var index = 0; index < target.Length; index++)
        {
            target[index] = source[columns[index]];
        }
    }

    // Output indexes whose ascending source cells fall inside [origin, origin + length).
    private static (int First, int End) OutputRange(int[] cells, long origin, int length)
        => (LowerBound(cells, origin), LowerBound(cells, origin + length));

    private static int LowerBound(int[] cells, long value)
    {
        var low = 0;
        var high = cells.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (cells[middle] < value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static bool Matches(double actual, double expected)
        => Math.Abs(actual - expected) <= CellSizeTolerance * expected;

    // The whole cell index a block origin sits on, or null when it is off the stored grid.
    private static long? RoundToCell(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > MaximumCellIndex)
        {
            return null;
        }

        var rounded = (long)Math.Round(value);
        return Math.Abs(value - rounded) <= BlockGridTolerance ? rounded : null;
    }

    private static int SampleBytes(int sampleType) => sampleType switch
    {
        3 or 4 => 1,
        5 or 6 => 2,
        7 or 8 => 4,
        _ => 0,
    };

    private static long ReadLittleEndianSample(ReadOnlySpan<byte> sample, int sampleType) => sampleType switch
    {
        3 => (sbyte)sample[0],
        4 => sample[0],
        5 => BinaryPrimitives.ReadInt16LittleEndian(sample),
        6 => BinaryPrimitives.ReadUInt16LittleEndian(sample),
        7 => BinaryPrimitives.ReadInt32LittleEndian(sample),
        _ => BinaryPrimitives.ReadUInt32LittleEndian(sample),
    };

    private readonly ref struct BlockHeader
    {
        public BlockHeader(ReadOnlySpan<byte> wkb)
        {
            var fields = new WkbFields(wkb);
            var skewed = Math.Abs(fields.Double(37)) > 0 || Math.Abs(fields.Double(45)) > 0;
            var northUp = fields.Double(5) > 0 && fields.Double(13) < 0;
            LittleEndian = fields.LittleEndian;
            CellWidth = fields.Double(5);
            CellHeight = -fields.Double(13);
            West = fields.Double(21);
            North = fields.Double(29);
            Width = fields.UInt16(57);
            Height = fields.UInt16(59);
            IsSingleNorthUpBand = fields.UInt16(1) == 0 && fields.UInt16(3) == 1 && !skewed && northUp;
        }

        public bool LittleEndian { get; }

        public double CellWidth { get; }

        public double CellHeight { get; }

        public double West { get; }

        public double North { get; }

        public int Width { get; }

        public int Height { get; }

        public bool IsSingleNorthUpBand { get; }
    }

    // Reads raster WKB header fields in the byte order the first byte declares.
    private readonly ref struct WkbFields
    {
        private readonly ReadOnlySpan<byte> _wkb;

        public WkbFields(ReadOnlySpan<byte> wkb)
        {
            _wkb = wkb;
            LittleEndian = wkb[0] == 1;
        }

        public bool LittleEndian { get; }

        public ushort UInt16(int offset) => LittleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(_wkb[offset..])
            : BinaryPrimitives.ReadUInt16BigEndian(_wkb[offset..]);

        public double Double(int offset) => LittleEndian
            ? BinaryPrimitives.ReadDoubleLittleEndian(_wkb[offset..])
            : BinaryPrimitives.ReadDoubleBigEndian(_wkb[offset..]);
    }
}
