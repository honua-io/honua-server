// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Tests.Features.Import;

public sealed class FileGdbUnsetOrdinateTests
{
    private const uint HasZFlag = 0x80000000;
    private const uint HasMFlag = 0x40000000;
    private const byte UnsetMeasure = 66;

    // Four vertices with envelope and sign-magnitude delta XY: (1,1) (11,1) (11,11) (1,11).
    private static readonly byte[] SquareVertices = [10, 10, 10, 10, 1, 1, 10, 0, 0, 10, 0x40 | 10, 0];
    private static readonly byte[] SingleVertex = [10, 10, 0, 0, 1, 1];
    private static readonly byte[] SquareParts = [4, 1, .. SquareVertices];
    private static readonly byte[] SquareMultipoint = [4, .. SquareVertices];
    private static readonly byte[] ElevationFive = [5, 0, 0, 0];

    public static TheoryData<uint, byte[], string> MeasuredShapes => new()
    {
        { 23, SquareParts, "LineString" },
        { 25, SquareParts, "Polygon" },
        { 28, SquareMultipoint, "MultiPoint" },
        { 50 | HasMFlag, SquareParts, "LineString" },
        { 51 | HasMFlag, SquareParts, "Polygon" },
        { 53 | HasMFlag, SquareMultipoint, "MultiPoint" },
        { 28, [1, .. SingleVertex], "MultiPoint" },
    };

    public static TheoryData<uint, byte[]> MeasuredShapesWithElevation => new()
    {
        { 13, SquareParts },
        { 15, SquareParts },
        { 18, SquareMultipoint },
        { 50 | HasZFlag | HasMFlag, SquareParts },
        { 51 | HasZFlag | HasMFlag, SquareParts },
        { 53 | HasZFlag | HasMFlag, SquareMultipoint },
    };

    [UnitTheory]
    [MemberData(nameof(MeasuredShapes))]
    public void ReadGeometry_MeasuresStoredAsOneMarker_ReadsTheShapeWithUnsetMeasures(uint typeCode, byte[] body, string geometryType)
    {
        var geometry = Read(typeCode, [.. body, UnsetMeasure]);

        geometry.GeometryType.Should().Be(geometryType);
        (geometry.Coordinates[0].X, geometry.Coordinates[0].Y).Should().Be((1d, 1d));
        geometry.Coordinates.Should().OnlyContain(vertex => double.IsNaN(vertex.M));
    }

    [UnitTheory]
    [MemberData(nameof(MeasuredShapesWithElevation))]
    public void ReadGeometry_MeasuresStoredAsOneMarkerAfterElevations_KeepsTheElevations(uint typeCode, byte[] body)
    {
        var geometry = Read(typeCode, [.. body, .. ElevationFive, UnsetMeasure]);

        geometry.Coordinates.Select(vertex => vertex.Z).Should().AllBeEquivalentTo(5d);
        geometry.Coordinates.Should().OnlyContain(vertex => double.IsNaN(vertex.M));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_FixtureShapeWithoutMeasures_ReadsItWithUnsetMeasures()
    {
        var root = Directory.CreateTempSubdirectory("honua-gdb-measures-").FullName;
        try
        {
            ZipFile.ExtractToDirectory(
                Path.Join(AppContext.BaseDirectory, "Features", "Import", "Fixtures", "multilinestringzm_with_dummy_m_array.gdb.zip"),
                root);

            var features = await FileGdbReader
                .ReadStreamingAsync(Path.Join(root, "sample.gdb"), sourceLayer: null, CancellationToken.None)
                .ToListAsync();

            var vertices = features.Should().ContainSingle().Which.Geometry.Coordinates;
            vertices.Should().HaveCount(4).And.OnlyContain(vertex => double.IsFinite(vertex.Z) && double.IsNaN(vertex.M));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnitTest]
    public void ReadGeometry_UnsetMeasureRepeatedForEveryVertex_ReadsUnsetMeasures()
    {
        var geometry = Read(23, [.. SquareParts, UnsetMeasure, 0, 0, 0]);

        geometry.Coordinates.Should().OnlyContain(vertex => double.IsNaN(vertex.M));
    }

    [UnitTest]
    public void ReadGeometry_FirstMeasureUnset_ReadsTheRemainingMeasures()
    {
        var geometry = Read(23, [.. SquareParts, UnsetMeasure, 7, 1, 0x40 | 8]);

        geometry.Coordinates.Select(vertex => vertex.M).Should().Equal(double.NaN, 5, 6, double.NaN);
    }

    [UnitTest]
    public void ReadGeometry_MeasuresSet_ReadsEachMeasure()
    {
        var geometry = Read(23, [.. SquareParts, 5, 1, 1, 1]);

        geometry.Coordinates.Select(vertex => vertex.M).Should().Equal(5, 6, 7, 8);
    }

    [UnitTheory]
    [InlineData(new byte[] { 5, 1 })]
    [InlineData(new byte[] { UnsetMeasure, 7, 1 })]
    public void ReadGeometry_MeasuresCutShort_IsStillUnreadable(byte[] storedMeasures)
    {
        var read = () => Read(23, [.. SquareParts, .. storedMeasures]);

        read.Should().Throw<UnreadableGeometryException>();
    }

    [UnitTheory]
    [InlineData(21u, new byte[] { 4, 5, 0 }, new[] { double.NaN, double.NaN })]
    [InlineData(9u, new byte[] { 4, 5, 0 }, new[] { double.NaN, double.NaN })]
    [InlineData(11u, new byte[] { 4, 5, 8, 0 }, new[] { 7, double.NaN })]
    [InlineData(11u, new byte[] { 4, 5, 0, 8 }, new[] { double.NaN, 7 })]
    [InlineData(52u | HasMFlag, new byte[] { 4, 5, 0 }, new[] { double.NaN, double.NaN })]
    [InlineData(52u | HasZFlag | HasMFlag, new byte[] { 4, 5, 0, 0 }, new[] { double.NaN, double.NaN })]
    public void ReadGeometry_PointOrdinateStoredAsZero_IsUnset(uint typeCode, byte[] body, double[] elevationAndMeasure)
    {
        var vertex = Read(typeCode, body).Coordinate;

        (vertex.X, vertex.Y, vertex.Z, vertex.M).Should().Be((3d, 4d, elevationAndMeasure[0], elevationAndMeasure[1]));
    }

    [UnitTheory]
    [InlineData(new byte[] { 0, 0 })]
    [InlineData(new byte[] { 0, 5 })]
    [InlineData(new byte[] { 4, 0 })]
    public void ReadGeometry_PointWithoutAPosition_IsEmpty(byte[] body)
        => Read(1, body).Should().BeOfType<Point>().Which.IsEmpty.Should().BeTrue();

    private static NtsGeometry Read(uint typeCode, byte[] body)
    {
        var unitGrid = new GdbGeometryDef { XYScale = 1, ZScale = 1, MScale = 1 };
        return new GdbGeometryReader(new GeometryFactory(), unitGrid).ReadGeometry([.. StoredTypeCode(typeCode), .. body])!;
    }

    private static List<byte> StoredTypeCode(uint typeCode)
    {
        var stored = new List<byte>();
        for (; typeCode >= 0x80; typeCode >>= 7)
        {
            stored.Add((byte)(typeCode | 0x80));
        }

        stored.Add((byte)typeCode);
        return stored;
    }
}
