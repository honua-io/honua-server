// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed class FileGdbReaderFidelityTests
{
    private const uint HasZFlag = 0x80000000;
    private const uint HasCurvesFlag = 0x20000000;

    // Four vertices, one part, envelope, then sign-magnitude delta XY (0x40 marks a negative
    // delta): (1,1) (11,1) (11,11) (1,11).
    private static readonly byte[] SquareBody = [4, 1, 10, 10, 10, 10, 1, 1, 10, 0, 0, 10, 0x40 | 10, 0];
    private static readonly byte[] SquareZValues = [5, 0, 0, 0];

    private static readonly GdbGeometryDef UnitScale = new() { XYScale = 1, ZScale = 1, MScale = 1 };

    [UnitTheory]
    [InlineData(32u, "multipatch")]
    [InlineData(31u, "multipatch")]
    [InlineData(54u, "multipatch")]
    [InlineData(51u | HasCurvesFlag, "true-curve")]
    [InlineData(50u | HasCurvesFlag, "true-curve")]
    [InlineData(51u | HasCurvesFlag | HasZFlag, "true-curve")]
    public void ReadGeometry_ShapeWithoutSimpleFeatureEquivalent_RefusesInsteadOfReturningNull(uint typeCode, string expectedKind)
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), UnitScale);

        var read = () => reader.ReadGeometry(Blob(typeCode, SquareBody));

        read.Should().Throw<NotSupportedException>().WithMessage($"*{expectedKind}*");
    }

    [UnitTest]
    public void ReadGeometry_GeneralPolygonWithZFlag_ReadsPolygonAndElevations()
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), UnitScale);

        var geometry = reader.ReadGeometry(Blob(51u | HasZFlag, [.. SquareBody, .. SquareZValues]));

        var polygon = geometry.Should().BeOfType<Polygon>().Subject;
        polygon.Area.Should().Be(100);
        polygon.Coordinates.Select(coordinate => coordinate.Z).Should().AllSatisfy(z => z.Should().BeApproximately(5, 1e-9));
    }

    [UnitTest]
    public void ReadGeometry_GeneralPolyline_ReadsLineString()
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), UnitScale);

        var geometry = reader.ReadGeometry(Blob(50u, SquareBody));

        geometry.Should().BeOfType<LineString>().Which.NumPoints.Should().Be(4);
    }

    [UnitTheory]
    [InlineData(5u, 8)]
    [InlineData(1u, 0)]
    public void ReadGeometry_ShapeCutShort_IsUnreadableInsteadOfNull(uint typeCode, int bodyLength)
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), UnitScale);

        var read = () => reader.ReadGeometry(Blob(typeCode, SquareBody[..bodyLength]));

        read.Should().Throw<UnreadableGeometryException>();
    }

    [UnitTest]
    public void ReadGeometry_ZValuesCutShort_IsUnreadableInsteadOfZeroFilled()
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), UnitScale);

        var read = () => reader.ReadGeometry(Blob(51u | HasZFlag, [.. SquareBody, .. SquareZValues[..2]]));

        read.Should().Throw<UnreadableGeometryException>();
    }

    [UnitTest]
    public void ReadGeometry_NullShape_StaysNull()
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), UnitScale);

        reader.ReadGeometry(Blob(0u, [])).Should().BeNull();
    }

    [UnitTest]
    public void ConvertFileGdbDate_DateOnlyField_KeepsTheCalendarDay()
    {
        var days = new DateTime(2026, 1, 15).ToOADate();

        GdbTableReader.ConvertFileGdbDate(days).Should().Be(new DateOnly(2026, 1, 15));
        GdbTableReader.ConvertFileGdbDate(double.NaN).Should().BeNull();
    }

    [UnitTest]
    public void ReadGeometry_GeneralPoint_ReadsPoint()
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), UnitScale);

        var geometry = reader.ReadGeometry(Blob(52u, [4, 5]));

        var point = geometry.Should().BeOfType<Point>().Subject;
        (point.X, point.Y).Should().Be((3d, 4d));
    }

    [UnitTheory]
    [InlineData("polygon", "MULTIPOLYGON (((0 0, 0 1, 1 1, 1 0, 0 0)))")]
    [InlineData("point", "POINT (1 2)")]
    [InlineData("linestring", "MULTILINESTRING ((1 2, 3 4))")]
    public async Task ReadLayerStreamingAsync_FixtureFeatureClass_MatchesTheReferenceReaderOrdinates(string layerName, string expectedWkt)
    {
        using var gdb = ExtractedGdb.Open();
        var layer = FileGdbReader.DiscoverLayers(gdb.Path).Single(candidate => candidate.Name == layerName);

        var first = await FileGdbReader.ReadLayerStreamingAsync(gdb.Path, layer, CancellationToken.None).FirstAsync();

        // One storage unit at this fixture's scale is 1e-9, so the tolerance catches an off-by-one ordinate.
        var expected = new NetTopologySuite.IO.WKTReader().Read(expectedWkt).Coordinates;
        var actual = first.Geometry!.Coordinates;
        actual.Should().HaveSameCount(expected);
        actual.Zip(expected, (read, reference) => read.Distance(reference)).Should().OnlyContain(gap => gap < 1e-11);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_SourceLayerNamed_ReadsOnlyThatFeatureClass()
    {
        using var gdb = ExtractedGdb.Open();
        var features = await FileGdbReader.ReadStreamingAsync(gdb.Path, "POINT", CancellationToken.None).ToListAsync();

        features.Where(feature => feature.Geometry is not null).Should().NotBeEmpty()
            .And.OnlyContain(feature => feature.Geometry is Point);
    }

    [UnitTest]
    public void ResolveImportLayer_SeveralFeatureClassesWithoutOrWithAnUnknownSourceLayer_SaysHowToChoose()
    {
        using var gdb = ExtractedGdb.Open();
        var layers = FileGdbReader.DiscoverLayers(gdb.Path);

        var unchosen = () => FileGdbReader.ResolveImportLayer(layers, sourceLayer: null);
        var unknown = () => FileGdbReader.ResolveImportLayer(layers, "roads");

        unchosen.Should().Throw<InvalidDataException>().WithMessage("*multiple feature classes (*point*); choose one with sourceLayer.");
        unknown.Should().Throw<InvalidDataException>().WithMessage("*no feature class named 'roads'*point*Choose one with sourceLayer.");
    }

    [UnitTest]
    public async Task ReadLayerStreamingAsync_MultipatchFeatureClass_FailsNamingTheGeometryAndFeatureClass()
    {
        using var gdb = ExtractedGdb.Open();
        var layer = FileGdbReader.DiscoverLayers(gdb.Path).Single(candidate => candidate.Name == "multipatch");

        var read = async () => await FileGdbReader.ReadLayerStreamingAsync(gdb.Path, layer, CancellationToken.None).CountAsync();

        await read.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*feature class 'multipatch'*multipatch (3D surface) geometry*");
    }

    [UnitTest]
    public async Task DiscoverLayers_CatalogRowDeletedBeforeFeatureClasses_PairsEachNameWithItsOwnFile()
    {
        using var gdb = ExtractedGdb.Open();
        var before = FileGdbReader.DiscoverLayers(gdb.Path);
        var multipointFile = before.Single(layer => layer.Name == "multipoint").FileNumber;
        var linestringFile = before.Single(layer => layer.Name == "linestring").FileNumber;

        gdb.DeleteFeatureClass(before.Single(layer => layer.Name == "point").FileNumber);
        var after = FileGdbReader.DiscoverLayers(gdb.Path);

        after.Should().NotContain(layer => layer.Name == "point");
        after.Single(layer => layer.Name == "multipoint").FileNumber.Should().Be(multipointFile);
        var linestring = after.Single(layer => layer.Name == "linestring");
        linestring.FileNumber.Should().Be(linestringFile);
        var geometryTypes = new HashSet<string>();
        await foreach (var feature in FileGdbReader.ReadLayerStreamingAsync(gdb.Path, linestring, CancellationToken.None))
        {
            geometryTypes.Add(feature.Geometry?.GeometryType ?? "none");
        }

        geometryTypes.Should().Contain(type => type.EndsWith(nameof(LineString), StringComparison.Ordinal))
            .And.NotContain(nameof(MultiPoint));
    }

    [UnitTest]
    public async Task ReadLayerStreamingAsync_RowDeletedInArcGis_KeepsEachRowsObjectIdAsAnAttribute()
    {
        using var gdb = ExtractedGdb.Open();
        var layer = FileGdbReader.DiscoverLayers(gdb.Path).Single(candidate => candidate.Name == "point");
        var before = await ReadObjectIdsAsync(gdb, layer);
        before.Should().HaveCountGreaterThan(2);

        gdb.DeleteRow(layer.FileNumber, objectId: 2);
        var after = await ReadObjectIdsAsync(gdb, layer);

        after.Should().Equal(before.Where(objectId => objectId != 2));
    }

    private static async Task<List<int>> ReadObjectIdsAsync(ExtractedGdb gdb, FileGdbReader.FileGdbLayerInfo layer)
    {
        var objectIds = new List<int>();
        await foreach (var feature in FileGdbReader.ReadLayerStreamingAsync(gdb.Path, layer, CancellationToken.None))
        {
            var name = feature.Attributes.GetNames().Single(name => name.Equals("OBJECTID", StringComparison.OrdinalIgnoreCase));
            objectIds.Add((int)feature.Attributes[name]);
        }

        return objectIds;
    }

    private static byte[] Blob(uint typeCode, byte[] body)
    {
        var blob = new List<byte>();
        var remaining = typeCode;
        while (remaining >= 0x80)
        {
            blob.Add((byte)(remaining | 0x80));
            remaining >>= 7;
        }

        blob.Add((byte)remaining);
        blob.AddRange(body);
        return [.. blob];
    }

    private sealed class ExtractedGdb : IDisposable
    {
        private readonly string _root;

        private ExtractedGdb(string root)
        {
            _root = root;
            Path = System.IO.Path.Join(root, "testopenfilegdb.gdb");
        }

        public string Path { get; }

        public static ExtractedGdb Open()
        {
            var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), $"honua-gdb-fidelity-{Guid.NewGuid():N}");
            ZipFile.ExtractToDirectory(
                System.IO.Path.Join(AppContext.BaseDirectory, "Features", "Import", "Fixtures", "testopenfilegdb.gdb.zip"),
                root);
            return new ExtractedGdb(root);
        }

        // Models a feature class deleted in ArcGIS: its catalog row is marked deleted in the
        // index and its data files are gone, while later tables keep their file numbers.
        public void DeleteFeatureClass(int catalogObjectId)
        {
            var indexPath = System.IO.Path.Join(Path, "a00000001.gdbtablx");
            var index = File.ReadAllBytes(indexPath);
            var entrySize = BitConverter.ToInt32(index, 12);
            Array.Clear(index, 16 + ((catalogObjectId - 1) * entrySize), entrySize);
            File.WriteAllBytes(indexPath, index);
            foreach (var file in Directory.GetFiles(Path, $"a{catalogObjectId:x8}.*"))
            {
                File.Delete(file);
            }
        }

        // Models a row deleted in ArcGIS: its index entry is cleared and the row keeps no ObjectID.
        public void DeleteRow(int fileNumber, int objectId)
        {
            var indexPath = System.IO.Path.Join(Path, $"a{fileNumber:x8}.gdbtablx");
            var index = File.ReadAllBytes(indexPath);
            var entrySize = BitConverter.ToInt32(index, 12);
            Array.Clear(index, 16 + ((objectId - 1) * entrySize), entrySize);
            File.WriteAllBytes(indexPath, index);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
