// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.IO;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.ApplyEdits)]
public sealed class GrpcEditGeometryFidelityTests
{
    [Flags]
    public enum Ordinates
    {
        XY = 0,
        Z = 1,
        M = 2,
        ZM = Z | M,
    }

    public static TheoryData<string, Ordinates> Dimensions() => new()
    {
        { "point", Ordinates.Z },
        { "point", Ordinates.M },
        { "point", Ordinates.ZM },
        { "multipoint", Ordinates.ZM },
        { "polyline", Ordinates.Z },
        { "polyline", Ordinates.ZM },
        { "polygon", Ordinates.ZM },
        { "multipolygon", Ordinates.M },
    };

    [UnitTheory]
    [MemberData(nameof(Dimensions))]
    public void ToFeatureEditBatch_GeometryWithZOrM_KeepsEveryOrdinate(string shape, Ordinates ordinates)
    {
        var request = new Proto.ApplyEditsRequest();
        request.Adds.Add(new Proto.Feature { Geometry = Shape(shape, ordinates) });
        request.Updates.Add(new Proto.Feature { Id = 7, Geometry = Shape(shape, ordinates) });

        var batch = GrpcConversionHelpers.ToFeatureEditBatch(request);

        foreach (var wkb in new[] { batch.Creates[0].Geometry, batch.Updates[0].Geometry })
        {
            var written = new WKBReader().Read(wkb).Coordinates;
            written.Should().NotBeEmpty();
            written.Select(static c => (c.Z, c.M)).Should().Equal(
                written.Select(c => (Ordinate(ordinates, Ordinates.Z, 30 + c.X), Ordinate(ordinates, Ordinates.M, 70 + c.X))),
                "every ordinate sent must survive the gRPC edit encoding");
        }
    }

    private static double Ordinate(Ordinates present, Ordinates ordinate, double value)
        => present.HasFlag(ordinate) ? value : double.NaN;

    [UnitTest]
    public void ToFeatureEditBatch_PackedOrdinatesWithZAndM_KeepsEveryOrdinate()
    {
        var path = new Proto.CoordinateSequence { HasZ = true, HasM = true };
        path.Ordinates.AddRange([1, 2, 31, 71, 3, 4, 33, 73]);
        var request = new Proto.ApplyEditsRequest();
        request.Adds.Add(new Proto.Feature { Geometry = new Proto.Geometry { Polyline = new Proto.PolylineGeometry { Paths = { path } } } });

        var written = new WKBReader().Read(GrpcConversionHelpers.ToFeatureEditBatch(request).Creates[0].Geometry);

        written.Coordinates.Select(static c => (c.Z, c.M)).Should().Equal((31d, 71d), (33d, 73d));
    }

    [UnitTest]
    public void ToFeatureEditBatch_PlanarGeometry_StaysTwoDimensional()
    {
        var request = new Proto.ApplyEditsRequest();
        request.Adds.Add(new Proto.Feature { Geometry = Shape("point", Ordinates.XY) });

        var wkb = GrpcConversionHelpers.ToFeatureEditBatch(request).Creates[0].Geometry!;

        BitConverter.ToUInt32(wkb, 1).Should().Be(1u, "a planar point keeps the plain 2D WKB type code");
    }

    private static Proto.Geometry Shape(string shape, Ordinates ordinates)
    {
        var ring = Sequence(ordinates, (0, 0), (4, 0), (4, 4), (0, 0));
        return shape switch
        {
            "point" => new Proto.Geometry { Point = Point(1, ordinates) },
            "multipoint" => new Proto.Geometry
            {
                MultiPoint = new Proto.MultiPointGeometry { Points = { Point(1, ordinates), Point(3, ordinates) } },
            },
            "polyline" => new Proto.Geometry
            {
                Polyline = new Proto.PolylineGeometry { Paths = { Sequence(ordinates, (1, 2), (3, 4)) } },
            },
            "polygon" => new Proto.Geometry { Polygon = new Proto.PolygonGeometry { Rings = { ring } } },
            _ => new Proto.Geometry
            {
                MultiPolygon = new Proto.MultiPolygonGeometry { Polygons = { new Proto.PolygonGeometry { Rings = { ring } } } },
            },
        };
    }

    private static Proto.PointGeometry Point(double x, Ordinates ordinates)
    {
        var coordinate = Coordinate(x, x + 1, ordinates);
        var point = new Proto.PointGeometry { X = coordinate.X, Y = coordinate.Y };
        if (coordinate.HasZ)
        {
            point.Z = coordinate.Z;
        }

        if (coordinate.HasM)
        {
            point.M = coordinate.M;
        }

        return point;
    }

    private static Proto.CoordinateSequence Sequence(Ordinates ordinates, params (double X, double Y)[] vertices)
    {
        var sequence = new Proto.CoordinateSequence();
        sequence.Coords.AddRange(vertices.Select(vertex => Coordinate(vertex.X, vertex.Y, ordinates)));
        return sequence;
    }

    private static Proto.Coordinate Coordinate(double x, double y, Ordinates ordinates)
    {
        var coordinate = new Proto.Coordinate { X = x, Y = y };
        if (ordinates.HasFlag(Ordinates.Z))
        {
            coordinate.Z = 30 + x;
        }

        if (ordinates.HasFlag(Ordinates.M))
        {
            coordinate.M = 70 + x;
        }

        return coordinate;
    }
}
