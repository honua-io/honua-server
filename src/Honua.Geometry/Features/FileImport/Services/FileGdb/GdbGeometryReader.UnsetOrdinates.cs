// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services.FileGdb;

internal sealed partial class GdbGeometryReader
{
    // An unset measure is stored as -2, below any valid measure. A shape with no measures at all keeps only the
    // first byte of that array.
    private const byte UnsetMeasuresMarker = 66;
    private const long UnsetStoredMeasure = -2;

    // Point ordinates are unsigned varints stored one above the scaled value; zero marks an unset ordinate.
    private static double? ReadPointOrdinate(ReadOnlySpan<byte> blob, ref int offset, OrdinateGrid grid)
    {
        var stored = GdbVarInt.ReadVarUInt(blob, ref offset);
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

    private double[]? ReadMCoordinates(ReadOnlySpan<byte> blob, ref int offset, int numPoints)
    {
        if (numPoints <= 0 || offset >= blob.Length)
        {
            return null;
        }

        if (numPoints > 1 && offset == blob.Length - 1 && blob[offset] == UnsetMeasuresMarker)
        {
            return null;
        }

        ValidateOriginAndScale(_geomDef.MOrigin, _geomDef.MScale, "M");
        // M values use the same zigzag-encoded signed varints as coordinates:
        // first absolute, subsequent delta-encoded, then descaled with the M
        // origin/scale from the geometry definition.
        var mValues = new double[numPoints];
        long mAcc = 0;

        for (var i = 0; i < numPoints; i++)
        {
            if (offset >= blob.Length)
            {
                throw new InvalidDataException("the geometry ends before all of its M values");
            }

            var dm = GdbVarInt.ReadVarInt(blob, ref offset);
            mAcc += dm;
            if (mAcc == UnsetStoredMeasure)
            {
                mValues[i] = double.NaN;
                continue;
            }

            var m = (double)mAcc / _geomDef.MScale + _geomDef.MOrigin;
            if (!double.IsFinite(m))
            {
                throw new InvalidDataException("FileGDB geometry contains a non-finite M ordinate.");
            }

            mValues[i] = m;
        }

        return mValues;
    }
}
