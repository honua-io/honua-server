// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.ZarrParser;

public readonly record struct ZarrSpatialAxisCells(double Min, double Max, int Count, bool IsAscending)
{
    // The half-open grid-index window of the cells a coordinate range overlaps; empty outside the axis.
    public (int Start, int Stop) Overlapping(double low, double high)
        => IsAscending
            ? (Clamp(Math.Floor(CellsFromMin(low))), Clamp(Math.Ceiling(CellsFromMin(high))))
            : (Clamp(Math.Floor(CellsFromMax(high))), Clamp(Math.Ceiling(CellsFromMax(low))));

    public (int Start, int Stop) Containing(double coordinate)
    {
        if (coordinate < Min || coordinate > Max)
        {
            return (0, 0);
        }

        var index = Math.Min(Count - 1, Clamp(Math.Floor(IsAscending ? CellsFromMin(coordinate) : CellsFromMax(coordinate))));
        return (index, index + 1);
    }

    private double CellsFromMin(double coordinate) => (coordinate - Min) / ((Max - Min) / Count);

    private double CellsFromMax(double coordinate) => (Max - coordinate) / ((Max - Min) / Count);

    private int Clamp(double value)
        => double.IsNaN(value) || value <= 0d ? 0 : value >= Count ? Count : (int)value;
}
