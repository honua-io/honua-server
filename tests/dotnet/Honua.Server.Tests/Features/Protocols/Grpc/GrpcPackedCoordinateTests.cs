// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.Query)]
public sealed class GrpcPackedCoordinateTests
{
    [Theory]
    [InlineData(Ordinates.XY)]
    [InlineData(Ordinates.XYZ)]
    [InlineData(Ordinates.XYM)]
    [InlineData(Ordinates.XYZM)]
    public void ToFeatureQuery_PackedPath_PreservesOrdinates(Ordinates dimensions)
    {
        var path = PackedPath(dimensions);
        var geometry = new Proto.Geometry { Polyline = new Proto.PolylineGeometry { Paths = { path } } };

        var query = GrpcConversionHelpers.ToFeatureQuery(new Proto.QueryFeaturesRequest
        {
            SpatialFilter = new Proto.SpatialFilter { Geometry = geometry }
        });

        var line = (MultiLineString)new WKBReader().Read(query.SpatialFilter!.Value.Geometry);
        line.NumPoints.Should().Be(2);
        AssertCoordinate(line.Coordinates[0], (1, 2), dimensions);
        AssertCoordinate(line.Coordinates[1], (3, 4), dimensions);
    }

    [Theory]
    [InlineData(Ordinates.XY)]
    [InlineData(Ordinates.XYZ)]
    [InlineData(Ordinates.XYM)]
    [InlineData(Ordinates.XYZM)]
    public void ToFeatureEditBatch_PackedPath_PreservesOrdinates(Ordinates dimensions)
    {
        var request = new Proto.ApplyEditsRequest
        {
            Adds = { new Proto.Feature
            {
                Geometry = new Proto.Geometry { Polyline = new Proto.PolylineGeometry { Paths = { PackedPath(dimensions) } } }
            } }
        };

        var batch = GrpcConversionHelpers.ToFeatureEditBatch(request);

        var feature = batch.Creates.Should().ContainSingle().Subject;
        var line = (MultiLineString)new WKBReader().Read(feature.Geometry!);
        AssertCoordinate(line.Coordinates[0], (1, 2), dimensions);
        AssertCoordinate(line.Coordinates[1], (3, 4), dimensions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToFeatureQuery_PackedPolygonRings_PreservesShellAndHole(bool multiPolygon)
    {
        var polygon = new Proto.PolygonGeometry
        {
            Rings =
            {
                new Proto.CoordinateSequence { Stride = 2, Ordinates = { 0, 0, 10, 0, 10, 10, 0, 10, 0, 0 } },
                new Proto.CoordinateSequence { Stride = 2, Ordinates = { 2, 2, 2, 4, 4, 4, 4, 2, 2, 2 } }
            }
        };
        var geometry = multiPolygon
            ? new Proto.Geometry { MultiPolygon = new Proto.MultiPolygonGeometry { Polygons = { polygon } } }
            : new Proto.Geometry { Polygon = polygon };

        var query = GrpcConversionHelpers.ToFeatureQuery(new Proto.QueryFeaturesRequest
        {
            SpatialFilter = new Proto.SpatialFilter { Geometry = geometry }
        });

        var result = new WKBReader().Read(query.SpatialFilter!.Value.Geometry);
        var actual = multiPolygon ? (Polygon)result.GetGeometryN(0) : (Polygon)result;
        actual.ExteriorRing.NumPoints.Should().Be(5);
        actual.NumInteriorRings.Should().Be(1);
        actual.Area.Should().Be(96);
    }

    private static Proto.CoordinateSequence PackedPath(Ordinates dimensions)
    {
        var hasZ = (dimensions & Ordinates.Z) != 0;
        var hasM = (dimensions & Ordinates.M) != 0;
        var path = new Proto.CoordinateSequence { Stride = (uint)(2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0)), HasZ = hasZ, HasM = hasM };
        foreach (var xy in new[] { (1d, 2d), (3d, 4d) })
        {
            path.Ordinates.Add(xy.Item1);
            path.Ordinates.Add(xy.Item2);
            if (hasZ) path.Ordinates.Add(5);
            if (hasM) path.Ordinates.Add(6);
        }
        return path;
    }

    private static void AssertCoordinate(Coordinate coordinate, (double X, double Y) expected, Ordinates dimensions)
    {
        coordinate.X.Should().Be(expected.X);
        coordinate.Y.Should().Be(expected.Y);
        if ((dimensions & Ordinates.Z) != 0) coordinate.Z.Should().Be(5);
        else coordinate.Z.Should().Be(double.NaN);
        if ((dimensions & Ordinates.M) != 0) coordinate.M.Should().Be(6);
        else coordinate.M.Should().Be(double.NaN);
    }
}
