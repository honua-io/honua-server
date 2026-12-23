// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services.FileGdb;

internal sealed partial class GdbGeometryReader
{
    // An unset measure is stored as -2, below any valid measure. A shape with no measures at all keeps only the
    // first byte of that array.
    private const byte UnsetMeasuresMarker = 66;
    private const long UnsetStoredMeasure = -2;

    private static bool HasOnlyUnsetMeasuresMarker(ReadOnlySpan<byte> remaining, int numPoints)
        => numPoints > 1 && remaining.Length == 1 && remaining[0] == UnsetMeasuresMarker;

    private double DecodeMeasure(long stored)
    {
        if (stored == UnsetStoredMeasure)
        {
            return double.NaN;
        }

        var measure = (double)stored / _geomDef.MScale + _geomDef.MOrigin;
        return double.IsFinite(measure)
            ? measure
            : throw new InvalidDataException("FileGDB geometry contains a non-finite M ordinate.");
    }

    // Point ordinates are unsigned varints stored one above the scaled value; zero marks an unset ordinate.
    private static double? DecodePointOrdinate(ulong stored, OrdinateGrid grid)
    {
        if (stored == 0)
        {
            return null;
        }

        ValidateOriginAndScale(grid.Origin, grid.Scale, grid.Axis);
        var ordinate = (((double)stored - 1) / grid.Scale) + grid.Origin;
        return double.IsFinite(ordinate)
            ? ordinate
            : throw new InvalidDataException($"FileGDB point geometry contains a non-finite {grid.Axis} ordinate.");
    }

    private readonly record struct OrdinateGrid(double Origin, double Scale, string Axis);
}
