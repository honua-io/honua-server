// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Google.Protobuf.Collections;
using NetTopologySuite.Geometries;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal enum CoordinateEncoding
{
    PerVertex,
    PackedOrdinates,
}

// Encodes and decodes geospatial.v1 packed ordinates [x0, y0, (z0), (m0), x1, ...].
// Stride 3 is XYZ unless has_m alone is set; stride 0 on decode is derived from has_z/has_m.
internal static class GrpcPackedOrdinates
{
    internal const int DefaultMaxVertices = 50_000;

    public static Proto.CoordinateSequence Encode(NetTopologySuite.Geometries.CoordinateSequence coordinates)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        if (coordinates.Count == 0)
        {
            return new Proto.CoordinateSequence();
        }

        var hasZ = coordinates.HasZ;
        var hasM = coordinates.HasM;
        var stride = 2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0);
        var sequence = new Proto.CoordinateSequence
        {
            Stride = (uint)stride,
            HasZ = hasZ,
            HasM = hasM,
            Ordinates = { Capacity = coordinates.Count * stride },
        };

        for (var i = 0; i < coordinates.Count; i++)
        {
            sequence.Ordinates.Add(coordinates.GetX(i));
            sequence.Ordinates.Add(coordinates.GetY(i));
            if (hasZ)
            {
                sequence.Ordinates.Add(coordinates.GetZ(i));
            }

            if (hasM)
            {
                sequence.Ordinates.Add(coordinates.GetM(i));
            }
        }

        return sequence;
    }

    public static int CountVertices(Proto.CoordinateSequence sequence)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        var (_, stride) = ResolveLayout(sequence);
        return sequence.Ordinates.Count / stride;
    }

    public static Coordinate[] Decode(Proto.CoordinateSequence sequence, int maxVertices = DefaultMaxVertices)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        var (layout, stride) = ResolveLayout(sequence);
        var ordinates = sequence.Ordinates;
        var vertexCount = ordinates.Count / stride;
        if (maxVertices > 0 && vertexCount > maxVertices)
        {
            throw GrpcConversionHelpers.InvalidArgument(
                $"Geometry vertex count ({vertexCount.ToString(CultureInfo.InvariantCulture)}) exceeds Limits:Geometry:MaxVerticesPerGeometry ({maxVertices.ToString(CultureInfo.InvariantCulture)}).");
        }

        var coordinates = new Coordinate[vertexCount];
        for (var vertex = 0; vertex < vertexCount; vertex++)
        {
            coordinates[vertex] = CreateCoordinate(ordinates, vertex * stride, layout);
        }

        return coordinates;
    }

    private static (Layout Layout, int Stride) ResolveLayout(Proto.CoordinateSequence sequence)
    {
        var hasM = sequence.HasM || sequence.Stride == 4;
        var hasZ = sequence.HasZ || sequence.Stride == 4 || (sequence.Stride == 3 && !hasM);
        var layout = (hasZ, hasM) switch
        {
            (true, true) => Layout.Xyzm,
            (true, false) => Layout.Xyz,
            (false, true) => Layout.Xym,
            _ => Layout.Xy,
        };
        var stride = layout is Layout.Xyzm ? 4 : layout is Layout.Xy ? 2 : 3;
        if ((sequence.Stride != 0 && sequence.Stride != stride) || sequence.Ordinates.Count % stride != 0)
        {
            throw GrpcConversionHelpers.InvalidArgument(
                "Packed ordinates must match stride, has_z and has_m, with a whole number of vertices.");
        }

        return (layout, stride);
    }

    private static Coordinate CreateCoordinate(RepeatedField<double> ordinates, int offset, Layout layout)
    {
        var x = ordinates[offset];
        var y = ordinates[offset + 1];
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            throw GrpcConversionHelpers.InvalidArgument("Geometry coordinates must be finite numbers.");
        }

        return layout switch
        {
            Layout.Xyzm => new CoordinateZM(x, y, FiniteOrNan(ordinates[offset + 2]), FiniteOrNan(ordinates[offset + 3])),
            Layout.Xyz => new CoordinateZ(x, y, FiniteOrNan(ordinates[offset + 2])),
            Layout.Xym => new CoordinateM(x, y, FiniteOrNan(ordinates[offset + 2])),
            _ => new Coordinate(x, y),
        };
    }

    private static double FiniteOrNan(double value)
        => double.IsInfinity(value)
            ? throw GrpcConversionHelpers.InvalidArgument("Geometry coordinates must be finite numbers.")
            : value;

    private enum Layout
    {
        Xy,
        Xyz,
        Xym,
        Xyzm,
    }
}
