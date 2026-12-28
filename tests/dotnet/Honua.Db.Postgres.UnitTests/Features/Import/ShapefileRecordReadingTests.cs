// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ShapefileRecordReadingTests
{
    private static readonly (double X, double Y)[] _bowTieWithUnequalLobes = [(0, 0), (0, 10), (4, 0), (4, 4), (0, 0)];
    private static readonly (double X, double Y)[] _square = [(0, 0), (0, 10), (10, 10), (10, 0), (0, 0)];

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadShapefile_SelfIntersectingPolygon_IsRepairedAndCountedNotEmptied()
    {
        var features = await Polygons(_bowTieWithUnequalLobes, _square).ReadFeaturesAsync();

        var repaired = features[0].Should().BeOfType<RepairedSourceGeometryFeature>().Subject;
        repaired.Geometry!.IsValid.Should().BeTrue();
        repaired.Geometry!.IsEmpty.Should().BeFalse();
        repaired.Geometry!.Area.Should().BeApproximately(116.0 / 7, 1e-9);
        features[1].Should().NotBeOfType<RepairedSourceGeometryFeature>();
        features[1].Geometry!.Area.Should().Be(100);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadShapefile_RingWrittenOpen_IsClosedAndKept()
    {
        var features = await Polygons(_square[..^1]).ReadFeaturesAsync();

        var repaired = features.Should().ContainSingle().Which.Should().BeOfType<RepairedSourceGeometryFeature>().Subject;
        repaired.Geometry!.Area.Should().BeApproximately(100, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadShapefile_SecondShellWrittenCounterClockwise_KeepsBothShells()
    {
        var shell = new (double X, double Y)[] { (0, 0), (0, 1), (1, 1), (1, 0), (0, 0) };
        var counterClockwiseShell = new (double X, double Y)[] { (5, 0), (6, 0), (6, 1), (5, 1), (5, 0) };
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(shell, counterClockwiseShell));
        shapefile.Rows.Add(["two"]);

        var feature = (await shapefile.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        feature.Geometry!.Area.Should().BeApproximately(2.0, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadShapefile_DecimalCommaNumerics_AreReadAsDecimalsAndBadValuesReported()
    {
        var shapefile = ShapefileTestFiles.Points(4);
        shapefile.Fields.Add(("AREA", 'N', 12, 2));
        string[] areas = ["1.50", "1,50", "2.25", "1,2,3"];
        for (var i = 0; i < areas.Length; i++)
        {
            shapefile.Rows[i] = [shapefile.Rows[i][0], areas[i]];
        }

        var features = await shapefile.ReadFeaturesAsync();

        features.Take(3).Select(feature => Convert.ToDouble(feature.Attributes["AREA"], System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal(1.5, 1.5, 2.25);
        features[3].Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("AREA");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void FieldsWithCommas_WhenCancelled_ThrowsOperationCanceledException()
    {
        var shapefile = ShapefileTestFiles.Points(4);
        shapefile.Fields.Add(("AREA", 'N', 12, 2));
        for (var i = 0; i < shapefile.Rows.Count; i++)
        {
            shapefile.Rows[i] = [shapefile.Rows[i][0], "1.50"];
        }

        var shpPath = ShapefileTestFiles.WriteToDirectory(shapefile.Build());
        try
        {
            var dbfPath = Path.ChangeExtension(shpPath, ".dbf");
            var structure = DbfStructure.Read(dbfPath, System.Text.Encoding.UTF8);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var act = () => structure.FieldsWithCommas(dbfPath, cts.Token);

            act.Should().Throw<OperationCanceledException>();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(shpPath)!, recursive: true);
        }
    }

    private static ShapefileTestFiles Polygons(params (double X, double Y)[][] polygons)
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        foreach (var polygon in polygons)
        {
            shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(polygon));
            shapefile.Rows.Add(["polygon"]);
        }

        return shapefile;
    }
}
