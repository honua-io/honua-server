// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

public sealed class AntimeridianShapefileImportTests
{
    public static TheoryData<string, (double X, double Y)[][], double> FullWidthShapefileRings => new()
    {
        { "world box", [Clockwise(-180, 360)], 3600 },
        { "world box with a hole", [Clockwise(-180, 360), Hole(20)], 3564 },
        { "world box and a second part", [Clockwise(-180, 360), [(0, 20), (0, 30), (10, 30), (10, 20), (0, 20)]], 3700 },
    };

    [UnitTheory]
    [MemberData(nameof(FullWidthShapefileRings))]
    public async Task ReadShapefile_PolygonFromMinus180To180_IsStoredAsWritten(
        string shape, (double X, double Y)[][] rings, double area)
    {
        var outcome = await ImportShapeAsync(rings);

        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.IsValid.Should().BeTrue(shape);
        stored.Area.Should().BeApproximately(area, 1e-6, shape);
        outcome.RepairedCount.Should().Be(0, shape);
    }

    public static TheoryData<string, (double X, double Y)[][], double> CrossingShapefileRings => new()
    {
        { "hole west of the antimeridian", [Clockwise(170, 20), Hole(172)], 164 },
        { "hole east of the antimeridian", [Clockwise(170, 20), Hole(182)], 164 },
        { "hole across the antimeridian", [Clockwise(170, 20), Hole(177)], 164 },
        { "hole written before its shell", [Hole(182), Clockwise(170, 20)], 164 },
        { "second part around Greenwich", [Clockwise(170, 20), Hole(182), Clockwise(-5, 10), Hole(-3)], 228 },
        { "no hole", [Clockwise(170, 20)], 200 },
    };

    [UnitTheory]
    [MemberData(nameof(CrossingShapefileRings))]
    public async Task ReadShapefile_ValidCrossingPolygon_IsStoredWithItsHolesAndNotRepaired(
        string shape, (double X, double Y)[][] rings, double area)
    {
        var outcome = await ImportShapeAsync(rings);

        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.IsValid.Should().BeTrue(shape);
        stored.Area.Should().BeApproximately(area, 1e-6, shape);
        outcome.RepairedCount.Should().Be(0, shape);
        outcome.SplitCount.Should().Be(1, shape);
    }

    public static TheoryData<string, (double X, double Y)[][], double> MaskShapefileRings => new()
    {
        { "mask before its hole", [Clockwise(-170, 340), Hole(0)], 3364 },
        { "hole before its mask", [Hole(0), Clockwise(-170, 340)], 3364 },
        { "island before the hole that holds it", [Clockwise(-170, 340), [(1, 3), (1, 4), (2, 4), (2, 3), (1, 3)], Hole(0)], 3365 },
    };

    [UnitTheory]
    [MemberData(nameof(MaskShapefileRings))]
    public async Task ReadShapefile_MaskWithHolesAlongItsLength_KeepsTheLongWayRound(
        string shape, (double X, double Y)[][] rings, double area)
    {
        var outcome = await ImportShapeAsync(rings);

        new WKBReader().Read(outcome.Wkb!).Area.Should().BeApproximately(area, 1e-6, shape);
        outcome.RepairedCount.Should().Be(0, shape);
    }

    [UnitTest]
    public async Task ReadShapefile_MaskWithAHoleThatCrossesItself_IsRepairedTheLongWayRound()
    {
        var outcome = await ImportShapeAsync([Clockwise(-170, 340), [(0, 2), (6, 2), (6, 8), (0, 8), (1, 1), (0, 2)], Hole(20)]);

        new WKBReader().Read(outcome.Wkb!).Area.Should().BeApproximately(3330, 1);
        outcome.RepairedCount.Should().Be(1);
    }

    [UnitTest]
    public async Task ReadShapefile_ValidCrossingPolygonWithMeasures_KeepsThem()
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 25 };
        shapefile.Shapes.Add(ShapefileTestFiles.MeasuredPolygonRecord(
            [(170, 0), (170, 10), (-170, 10), (-170, 0), (170, 0)], [1, 2, 3, 4, 1]));
        shapefile.Rows.Add(["shape"]);
        var feature = (await shapefile.ReadFeaturesAsync(sourceSrid: 4326)).Should().ContainSingle().Subject;
        feature.Geometry!.SRID = 4326;

        var outcome = ImportedGeometry.CreateWkbWithTally(CreateService(), feature, targetSrid: 4326);

        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.Area.Should().BeApproximately(200, 1e-6);
        stored.Coordinates.Where(point => Math.Abs(point.X) < 171).Select(point => point.M).Should().BeSubsetOf([1, 2, 3, 4]).And.Contain([1, 2, 3, 4]);
    }

    public static TheoryData<string, (double X, double Y)[][], double> CoastlineShapefileRings => new()
    {
        { "level crossing below the hole", [Coastline(4, 5), Hole(165, 10)], 274 },
        { "sloped crossing below the hole", [Coastline(4, 6), Hole(165, 10)], 279 },
        { "level crossing above the hole", [Coastline(16, 17), Hole(165, 2)], 274 },
    };

    [UnitTheory]
    [MemberData(nameof(CoastlineShapefileRings))]
    public async Task ReadShapefile_ShellThatCrossesOnlyPartOfItsHeight_IsStoredWithItsHoleInEveryMode(
        string shape, (double X, double Y)[][] rings, double area)
    {
        foreach (var mode in new[] { ValidationMode.Repair, ValidationMode.Strict })
        {
            var outcome = await ImportShapeAsync(rings, mode);

            outcome.Skipped.Should().BeFalse(shape);
            new WKBReader().Read(outcome.Wkb!).Area.Should().BeApproximately(area, 1e-6, shape);
            outcome.RepairedCount.Should().Be(0, shape);
        }
    }

    private static (double X, double Y)[] Coastline(double crossingSouth, double crossingNorth)
        => [(160, 0), (160, 20), (175, 20), (175, crossingNorth), (185, crossingSouth + 1), (185, crossingSouth), (175, crossingSouth), (175, 0), (160, 0)];

    [UnitTest]
    public async Task ReadShapefile_CrossingPolygonThatIntersectsItself_IsRepairedAroundTheAntimeridian()
    {
        var outcome = await ImportShapeAsync([[(170, 0), (190, 10), (190, 0), (170, 10), (170, 0)]]);

        new WKBReader().Read(outcome.Wkb!).Area.Should().BeApproximately(100, 1e-6);
        outcome.RepairedCount.Should().Be(1);
        outcome.SplitCount.Should().Be(1);
    }

    private static async Task<WkbTallyOutcome> ImportShapeAsync(
        (double X, double Y)[][] rings, ValidationMode mode = ValidationMode.Repair)
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(
            [.. rings.Select(ring => ring.Select(point => (point.X > 180 ? point.X - 360 : point.X, point.Y)).ToArray())]));
        shapefile.Rows.Add(["shape"]);
        var feature = (await shapefile.ReadFeaturesAsync(sourceSrid: 4326)).Should().ContainSingle().Subject;
        feature.Geometry!.SRID = 4326;
        return ImportedGeometry.CreateWkbWithTally(CreateService(mode), feature, targetSrid: 4326);
    }

    private static (double X, double Y)[] Clockwise(double west, double width)
        => [(west, 0), (west, 10), (west + width, 10), (west + width, 0), (west, 0)];

    private static (double X, double Y)[] Hole(double west, double south = 2)
        => [(west, south), (west + 6, south), (west + 6, south + 6), (west, south + 6), (west, south)];

    private static StreamingFileImportService CreateService(ValidationMode mode = ValidationMode.Repair)
        => new(
            new ThrowingConnectionProvider(),
            new NoopCrsDetectionService(),
            new TestFileFormatDetectionService(),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            limits: new ImportLimits { GeometryValidityMode = mode, SkipInvalidGeometry = true });
}
