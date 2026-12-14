// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal sealed class PointCellSet : IDisposable
{
    // Bound the scratch bitmap to 512 KiB even for very large exports.
    private const int MaxSide = 2048;
    private readonly float _cellSize;
    private readonly int _width;
    private readonly int _height;
    private ulong[] _bits;
    private HashSet<(int X, int Y)>? _overflow;

    internal PointCellSet(SKRectI bounds, float cellSize)
    {
        _cellSize = cellSize;
        _width = Math.Clamp(Cell(bounds.Right), 0, MaxSide - 1) + 1;
        _height = Math.Clamp(Cell(bounds.Bottom), 0, MaxSide - 1) + 1;
        var length = (_width * _height + 63) / 64;
        _bits = ArrayPool<ulong>.Shared.Rent(length);
        _bits.AsSpan(0, length).Clear();
    }

    internal bool Add(SKPoint point)
    {
        var x = Cell(point.X);
        var y = Cell(point.Y);
        // Bounds only size the bitmap. Symbols outside the clip can still be visible.
        if ((uint)x >= (uint)_width || (uint)y >= (uint)_height)
        {
            return (_overflow ??= []).Add((x, y));
        }

        var index = y * _width + x;
        ref var word = ref _bits[index / 64];
        var mask = 1UL << (index % 64);
        if ((word & mask) != 0)
        {
            return false;
        }

        word |= mask;
        return true;
    }

    public void Dispose()
    {
        if (_bits.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_bits);
            _bits = [];
        }
    }

    private int Cell(float coordinate) => (int)MathF.Floor(coordinate / _cellSize);
}
