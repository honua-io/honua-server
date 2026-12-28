// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Geoprocessing.Execution;

internal static class FeatureStreamEwkbCodec
{
    public static (bool HasZ, bool HasM) ProbeOrdinates(Geometry geometry)
    {
        var probe = new OrdinateProbe();
        geometry.Apply(probe);
        return (probe.HasZ, probe.HasM);
    }

    public static string? EncodeIfHasM(Geometry? geometry)
    {
        if (geometry is null || geometry.IsEmpty)
        {
            return null;
        }

        var (hasZ, hasM) = ProbeOrdinates(geometry);
        if (!hasM)
        {
            return null;
        }

        var writer = new GeometryWkbWriter
        {
            EmbedsSrid = geometry.SRID > 0,
            WritesZ = hasZ,
            WritesM = true,
        };
        return Convert.ToBase64String(writer.Write(geometry));
    }

    public static Geometry DecodeBase64(string base64, int fallbackSrid = 0)
    {
        if (base64.Length > DurableFeatureStream.MaximumLineBytes)
        {
            throw new InvalidDataException("Encoded EWKB geometry exceeds the bounded row limit.");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Encoded EWKB geometry is not valid base64.", ex);
        }

        return DecodeBytes(bytes, fallbackSrid);
    }

    public static Geometry DecodeBytes(byte[] bytes, int fallbackSrid = 0)
    {
        if (bytes.Length == 0 || bytes.Length > DurableFeatureStream.MaximumLineBytes)
        {
            throw new InvalidDataException("EWKB geometry payload is empty or exceeds the bounded row limit.");
        }

        Geometry geometry;
        try
        {
            geometry = GeometryExecutorSupport.ReadBoundedWkb(bytes);
        }
        catch (Exception ex) when (ex is ParseException or ArgumentException or IndexOutOfRangeException or EndOfStreamException or IOException)
        {
            throw new InvalidDataException("EWKB geometry payload is malformed.", ex);
        }

        ValidateFiniteCoordinates(geometry);
        if (geometry.SRID <= 0 && fallbackSrid > 0)
        {
            geometry.SRID = fallbackSrid;
        }

        return geometry;
    }

    private static void ValidateFiniteCoordinates(Geometry geometry)
    {
        var checker = new FiniteCoordinateChecker();
        geometry.Apply(checker);
        if (!checker.AllFinite)
        {
            throw new InvalidDataException("EWKB geometry contains non-finite coordinates.");
        }
    }

    private sealed class OrdinateProbe : ICoordinateSequenceFilter
    {
        public bool HasZ { get; private set; }
        public bool HasM { get; private set; }
        public bool Done => HasZ && HasM;
        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            if (!HasZ && seq.HasZ && double.IsFinite(seq.GetZ(i)))
            {
                HasZ = true;
            }

            if (!HasM && seq.HasM && double.IsFinite(seq.GetM(i)))
            {
                HasM = true;
            }
        }
    }

    private sealed class FiniteCoordinateChecker : ICoordinateSequenceFilter
    {
        public bool AllFinite { get; private set; } = true;
        public bool Done => !AllFinite;
        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            if (!double.IsFinite(seq.GetX(i)) || !double.IsFinite(seq.GetY(i))
                || (seq.HasZ && !double.IsNaN(seq.GetZ(i)) && !double.IsFinite(seq.GetZ(i)))
                || (seq.HasM && !double.IsNaN(seq.GetM(i)) && !double.IsFinite(seq.GetM(i))))
            {
                AllFinite = false;
            }
        }
    }
}
