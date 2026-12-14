// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

public static class FiniteCoordinateValidator
{
    public static bool HasOnlyFiniteCoordinates(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (geometry.IsEmpty)
        {
            return true;
        }

        var filter = new FiniteCoordinateSequenceFilter();
        geometry.Apply(filter);
        return filter.AllFinite;
    }

    private sealed class FiniteCoordinateSequenceFilter : ICoordinateSequenceFilter
    {
        public bool AllFinite { get; private set; } = true;

        public bool Done => !AllFinite;

        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            if (!double.IsFinite(seq.GetX(i)) || !double.IsFinite(seq.GetY(i)))
            {
                AllFinite = false;
                return;
            }

            if (seq.HasZ && double.IsInfinity(seq.GetZ(i)))
            {
                AllFinite = false;
                return;
            }

            if (seq.HasM && double.IsInfinity(seq.GetM(i)))
            {
                AllFinite = false;
            }
        }
    }
}
