// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.ZarrParser;

public readonly record struct ZarrSpatialAxisCells
{
    private const double EdgeTolerance = 1e-9;

    private double Min { get; init; }

    private double Max { get; init; }

    private int Count { get; init; }

    private bool IsAscending { get; init; }

    public static ZarrSpatialAxisCells AlongX(ZarrStoreMetadata metadata, int count)
        => new() { Min = metadata.Extent.XMin, Max = metadata.Extent.XMax, Count = count, IsAscending = true };

    public static ZarrSpatialAxisCells AlongY(ZarrStoreMetadata metadata, int count)
        => new() { Min = metadata.Extent.YMin, Max = metadata.Extent.YMax, Count = count, IsAscending = metadata.YAxisAscending };

    // The half-open grid-index window of the cells a coordinate range overlaps; empty outside the axis.
    public (int Start, int Stop) Overlapping(double low, double high)
        => IsAscending
            ? (Clamp(SnapFloor(CellsFromMin(low))), Clamp(SnapCeiling(CellsFromMin(high))))
            : (Clamp(SnapFloor(CellsFromMax(high))), Clamp(SnapCeiling(CellsFromMax(low))));

    public (int Start, int Stop) Overlapping(double low, double high, int cellMargin)
    {
        var (start, stop) = Overlapping(low, high);
        if (stop <= start || cellMargin <= 0)
        {
            return (start, stop);
        }

        var widenedStart = start > cellMargin ? start - cellMargin : 0;
        var widenedStop = Count - stop > cellMargin ? stop + cellMargin : Count;
        return (widenedStart, widenedStop);
    }

    public (int Start, int Stop) Containing(double coordinate)
    {
        if (coordinate < Min || coordinate > Max)
        {
            return (0, 0);
        }

        var index = Math.Min(Count - 1, Clamp(SnapFloor(IsAscending ? CellsFromMin(coordinate) : CellsFromMax(coordinate))));
        return (index, index + 1);
    }

    private static double SnapFloor(double cell) => Math.Floor(cell + EdgeTolerance);

    private static double SnapCeiling(double cell) => Math.Ceiling(cell - EdgeTolerance);

    private double CellsFromMin(double coordinate) => (coordinate - Min) / ((Max - Min) / Count);

    private double CellsFromMax(double coordinate) => (Max - coordinate) / ((Max - Min) / Count);

    private int Clamp(double value)
        => double.IsNaN(value) || value <= 0d ? 0 : value >= Count ? Count : (int)value;
}
