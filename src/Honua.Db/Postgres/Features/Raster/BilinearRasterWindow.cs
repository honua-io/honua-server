// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Data.Common;
using System.Numerics;
using System.Runtime.InteropServices;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.Raster;

// An exact native grid needs only its own cells. Other grids need a 2x2 neighbourhood per centre.
// The canvas fills gaps and off-coverage cells with the declared source NoData sample.
internal sealed class BilinearRasterWindow
{
    private readonly record struct Axis(double Start, double Step, int Count);
    private readonly record struct Tap(int Offset, double Fraction);

    private enum Kernel
    {
        Native = 1,
        Bilinear = 2
    }

    private readonly Kernel _kernel;
    private readonly Tap[] _x;
    private readonly Tap[] _y;
    private readonly StretchBounds _bounds;

    private BilinearRasterWindow((Tap[] X, Tap[] Y) taps, Kernel kernel, StretchBounds bounds)
    {
        (_x, _y) = taps;
        _kernel = kernel;
        _bounds = bounds;
        Columns = IndexWindow(_x, kernel);
        Rows = IndexWindow(_y, kernel);
    }

    public int[] Columns { get; }

    public int[] Rows { get; }

    public static BilinearRasterWindow? TryCreate(DbDataReader reader, NativeBlockWindow frame)
    {
        if (!BitConverter.IsLittleEndian || reader.IsDBNull(8) || reader.IsDBNull(9))
        {
            return null;
        }

        var min = reader.GetDouble(8);
        var max = reader.GetDouble(9);
        if (!double.IsFinite(min) || !double.IsFinite(max) || min > max)
        {
            return null;
        }

        // Inverse Web Mercator is separable. Project each row and column centre once, including
        // the nonlinear latitude axis, so the inner loop is identical to the same-CRS case.
        var project = reader.GetBoolean(10);
        var x = MapAxis(new Axis(frame.West, frame.CellWidth, frame.Columns), (reader.GetDouble(0), reader.GetDouble(2)),
            project ? static m => WebMercatorMath.WebMercatorToLonLat(m, 0).Lon : null);
        var y = MapAxis(new Axis(frame.North, -frame.CellHeight, frame.Rows), (reader.GetDouble(1), reader.GetDouble(3)),
            project ? static m => WebMercatorMath.WebMercatorToLonLat(0, m).Lat : null);
        if (x is null || y is null)
        {
            return null;
        }

        var kernel = IsNative(x) && IsNative(y) ? Kernel.Native : Kernel.Bilinear;
        if ((long)Length(x, kernel) * Length(y, kernel) > RasterNativeBlockWindow.MaximumCells)
        {
            return null;
        }

        var pixelType = reader.FieldCount > 11 && !reader.IsDBNull(11) ? reader.GetString(11) : null;
        var bounds = DefaultDisplayStretch.Resolve(
            [new RasterStatistics { Band = 1, MinValue = min, MaxValue = max, PixelType = pixelType }]);
        return new BilinearRasterWindow((x, y), kernel, bounds?[0] ?? new StretchBounds(0, 255));
    }

    private static Tap[]? MapAxis(
        Axis target, (double Start, double Step) source, Func<double, double>? project)
    {
        var count = target.Count;
        var first = (target.Start - source.Start) / source.Step;
        var step = target.Step / source.Step;
        var taps = new Tap[count];
        for (var i = 0; i < count; i++)
        {
            var position = project is null
                ? first + (i + 0.5) * step - 0.5
                : (project(target.Start + (i + 0.5) * target.Step) - source.Start) / source.Step - 0.5;
            if (!double.IsFinite(position) || Math.Abs(position) > RasterBlockCanvas.MaximumCellIndex)
            {
                return null;
            }

            var left = (int)Math.Floor(position);
            // Decimal cell sizes can shift an exact edge a few ulps. Assign ties to the
            // right/bottom cell consistently so the NoData mask does not flicker.
            var fraction = position - left;
            taps[i] = new Tap(left, Math.Abs(fraction - 0.5) < 1e-9 ? 0.5 : fraction);
        }

        return taps;
    }

    private static bool IsNative(Tap[] taps)
    {
        var first = taps[0].Offset;
        for (var i = 0; i < taps.Length; i++)
        {
            if (taps[i].Offset != first + i || taps[i].Fraction != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static int Length(Tap[] taps, Kernel kernel) => taps[^1].Offset - taps[0].Offset + (int)kernel;

    private static int[] IndexWindow(Tap[] taps, Kernel kernel)
    {
        var first = taps[0].Offset;
        var cells = Enumerable.Range(first, Length(taps, kernel)).ToArray();
        for (var i = 0; i < taps.Length; i++)
        {
            taps[i] = taps[i] with { Offset = taps[i].Offset - first };
        }

        return cells;
    }

    public byte[] Encode(ReadOnlySpan<byte> source, (int Type, long NoData) band, CancellationToken cancellationToken)
        => band.Type switch
        {
            3 => Render<sbyte>(source, band.NoData, cancellationToken),
            4 => Render<byte>(source, band.NoData, cancellationToken),
            5 => Render<short>(source, band.NoData, cancellationToken),
            6 => Render<ushort>(source, band.NoData, cancellationToken),
            7 => Render<int>(source, band.NoData, cancellationToken),
            8 => Render<uint>(source, band.NoData, cancellationToken),
            _ => throw new InvalidOperationException("Expected a native integer band."),
        };

    private byte[] Render<T>(ReadOnlySpan<byte> source, long noData, CancellationToken cancellationToken)
        where T : unmanaged, INumber<T>
        => _kernel == Kernel.Native
            ? RenderNative<T>(source, noData, cancellationToken)
            : RenderInterpolated<T>(source, noData, cancellationToken);

    private byte[] RenderNative<T>(ReadOnlySpan<byte> source, long noData, CancellationToken cancellationToken)
        where T : unmanaged, INumber<T>
    {
        var values = MemoryMarshal.Cast<byte, T>(source);
        var count = _x.Length * _y.Length;
        var buffer = ArrayPool<ushort>.Shared.Rent(count);
        try
        {
            // TryCreate requires little-endian storage. Each ushort holds a gray byte and its alpha.
            var samples = buffer.AsSpan(0, count);
            var scale = 255.0 / (_bounds.Hi - _bounds.Lo);
            for (var start = 0; start < count; start += _x.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = values.Slice(start, _x.Length);
                var output = samples.Slice(start, _x.Length);
                for (var x = 0; x < row.Length; x++)
                {
                    var value = long.CreateChecked(row[x]);
                    output[x] = value == noData
                        ? (ushort)0
                        : (ushort)(0xff00 | (byte)Math.Clamp(Math.Round((value - _bounds.Lo) * scale), 0, 255));
                }
            }

            return PngEncoder.EncodeSamples(MemoryMarshal.AsBytes(samples), _x.Length, _y.Length, bands: 2, bits: 8, transparency: null);
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(buffer);
        }
    }

    private byte[] RenderInterpolated<T>(ReadOnlySpan<byte> source, long noData, CancellationToken cancellationToken)
        where T : unmanaged, INumber<T>
    {
        var values = MemoryMarshal.Cast<byte, T>(source);
        var samples = new byte[_x.Length * _y.Length * 2];
        var scale = 255.0 / (_bounds.Hi - _bounds.Lo);
        var output = 0;
        foreach (var row in _y)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var top = values.Slice(row.Offset * Columns.Length, Columns.Length);
            var bottom = values.Slice((row.Offset + 1) * Columns.Length, Columns.Length);
            var nearest = row.Fraction < 0.5 ? top : bottom;
            foreach (var col in _x)
            {
                var i = col.Offset;
                if (long.CreateChecked(nearest[col.Fraction < 0.5 ? i : i + 1]) != noData)
                {
                    var a = long.CreateChecked(top[i]);
                    var b = long.CreateChecked(top[i + 1]);
                    var c = long.CreateChecked(bottom[i]);
                    var d = long.CreateChecked(bottom[i + 1]);
                    var value = Interpolate((a, b, c, d), (col.Fraction, row.Fraction), noData);
                    samples[output] = (byte)Math.Clamp(Math.Round((value - _bounds.Lo) * scale), 0, 255);
                    samples[output + 1] = byte.MaxValue;
                }

                output += 2;
            }
        }

        return PngEncoder.EncodeSamples(samples, _x.Length, _y.Length, bands: 2, bits: 8, transparency: null);
    }

    // A valid centre remains opaque even when a neighbour is missing or the stretched intensity is zero.
    private static double Interpolate(
        (long A, long B, long C, long D) values, (double X, double Y) weights, long noData)
    {
        var (a, b, c, d) = values;
        var (x, y) = weights;
        if (a != noData && b != noData && c != noData && d != noData)
        {
            var top = a + x * (b - a);
            return top + y * (c + x * (d - c) - top);
        }

        var wa = a == noData ? 0 : (1 - x) * (1 - y);
        var wb = b == noData ? 0 : x * (1 - y);
        var wc = c == noData ? 0 : (1 - x) * y;
        var wd = d == noData ? 0 : x * y;
        return (wa * a + wb * b + wc * c + wd * d) / (wa + wb + wc + wd);
    }
}
