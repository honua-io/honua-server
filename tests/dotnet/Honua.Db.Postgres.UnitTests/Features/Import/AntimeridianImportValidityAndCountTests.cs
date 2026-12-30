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

public sealed class AntimeridianImportValidityAndCountTests
{
    private const string CrossingPolygonWithEastHole =
        "POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0), (172 2, 178 2, 178 8, 172 8, 172 2))";

    [UnitTheory]
    [InlineData(ValidationMode.Strict)]
    [InlineData(ValidationMode.Repair)]
    public void CreateWkb_ValidCrossingPolygonWithHole_IsValidatedAfterCutWithoutBeingRefusedOrRepaired(
        ValidationMode mode)
    {
        var service = CreateService(new ImportLimits
        {
            GeometryValidityMode = mode,
            SkipInvalidGeometry = true,
        });
        var feature = new Feature(Geographic(CrossingPolygonWithEastHole), new AttributesTable());
        feature.Geometry!.IsValid.Should().BeFalse("uncut planar geometry appears to have its hole outside the shell");

        var outcome = ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 4326);

        outcome.Skipped.Should().BeFalse();
        outcome.SplitAtAntimeridian.Should().BeTrue();
        outcome.RepairedCount.Should().Be(0);
        outcome.SplitCount.Should().Be(1);
        outcome.Warnings.Should().ContainSingle(w => w.Contains("180°", StringComparison.Ordinal) && w.Contains("split", StringComparison.OrdinalIgnoreCase));

        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.Should().BeOfType<MultiPolygon>();
        stored.IsValid.Should().BeTrue();
        stored.Area.Should().BeApproximately(164d, 1e-6);
    }

    [UnitTest]
    public void CreateWkb_GeographicLineWithEdgeOver180Degrees_EmitsLongEdgeWarningAndSplitCount()
    {
        var service = CreateService(new ImportLimits());
        var feature = new Feature(Geographic("LINESTRING (-120 0, 120 0)"), new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 4326);

        outcome.Skipped.Should().BeFalse();
        outcome.SplitAtAntimeridian.Should().BeTrue();
        outcome.SplitCount.Should().Be(1);
        outcome.Warnings.Should().ContainSingle(w =>
            w.Contains("1 feature(s)", StringComparison.Ordinal)
            && w.Contains("more than 180°", StringComparison.Ordinal)
            && w.Contains("intermediate vertices", StringComparison.Ordinal));
    }

    [UnitTest]
    public void CreateWkb_GenuinelyInvalidNonCrossingPolygon_StillRejectedInStrictAndRepairedInRepair()
    {
        const string bowtie = "POLYGON ((0 0, 10 10, 10 0, 0 10, 0 0))";

        var strictService = CreateService(new ImportLimits
        {
            GeometryValidityMode = ValidationMode.Strict,
            SkipInvalidGeometry = true,
        });
        var strictOutcome = ImportedGeometry.CreateWkbWithTally(strictService, new Feature(Geographic(bowtie), new AttributesTable()), 4326);
        strictOutcome.Skipped.Should().BeTrue();
        strictOutcome.SplitCount.Should().Be(0);

        var repairService = CreateService(new ImportLimits
        {
            GeometryValidityMode = ValidationMode.Repair,
            SkipInvalidGeometry = true,
        });
        var repairOutcome = ImportedGeometry.CreateWkbWithTally(repairService, new Feature(Geographic(bowtie), new AttributesTable()), 4326);
        repairOutcome.Skipped.Should().BeFalse();
        repairOutcome.RepairedCount.Should().Be(1);
        repairOutcome.SplitCount.Should().Be(0);
    }

    [UnitTest]
    public void CreateWkb_CrossingPolygonThatNeedsRepair_IsStoredTheShortWayAndCountedAsSplit()
    {
        var service = CreateService(new ImportLimits());
        var feature = new Feature(
            Geographic("POLYGON ((170 0, -170 0, -170 10, 170 10, 172 3, 168 3, 172 7, 170 0))"),
            new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 4326);

        outcome.RepairedCount.Should().Be(1);
        outcome.SplitAtAntimeridian.Should().BeTrue();
        outcome.SplitCount.Should().Be(1);
        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.IsValid.Should().BeTrue();
        stored.Area.Should().BeInRange(150, 250, "the shape spans about 20 degrees, not the 340 degrees of its complement");
    }

    [UnitTheory]
    [InlineData("POLYGON ((170 0, -170 10, -170 0, 170 10, 170 0))", 100)]
    [InlineData("POLYGON ((-170 0, 170 10, 170 0, -170 10, -170 0))", 100)]
    [InlineData("MULTIPOLYGON (((170 0, -170 10, -170 0, 170 10, 170 0)), ((0 0, 10 0, 10 10, 0 10, 0 0)))", 200)]
    [InlineData("MULTIPOLYGON (((170 0, -170 10, -170 0, 170 10, 170 0)), ((-175 0, -170 0, -170 10, -175 10, -175 0)))", 112.5)]
    [InlineData("GEOMETRYCOLLECTION (POLYGON ((170 0, -170 10, -170 0, 170 10, 170 0)), LINESTRING (175 20, -175 20))", 100)]
    [InlineData("GEOMETRYCOLLECTION (POLYGON ((170 0, -170 10, -170 0, 170 10, 170 0)), POLYGON EMPTY)", 100)]
    [InlineData("POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0), (175 2, 175 8, 175 5, 175 2))", 200)]
    [InlineData("POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0), (-180 5, 180 5, -180 5, -180 5))", 200)]
    public void CreateWkb_CrossingEdgesThatIntersectEachOther_AreRepairedAroundTheAntimeridian(string wkt, double area)
    {
        var feature = new Feature(Geographic(wkt), new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(CreateService(new ImportLimits()), feature, targetSrid: 4326);

        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.IsValid.Should().BeTrue();
        stored.Area.Should().BeApproximately(area, 1e-6);
        stored.EnvelopeInternal.MaxX.Should().Be(180);
        outcome.RepairedCount.Should().Be(1);
        outcome.SplitCount.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("GEOMETRYCOLLECTION (POLYGON ((0 0, 10 10, 10 0, 0 10, 0 0)), LINESTRING (175 20, -175 20))", 1)]
    [InlineData("MULTIPOLYGON (((180 0, -170 10, -170 0, 180 10, 180 0)), ((0 0, 10 0, 10 10, 0 10, 0 0)))", 0)]
    public void CreateWkb_RepairedShape_IsCountedAsSplitOnlyWhenAPartWasCut(string wkt, int splitCount)
    {
        var outcome = ImportedGeometry.CreateWkbWithTally(
            CreateService(new ImportLimits()), new Feature(Geographic(wkt), new AttributesTable()), targetSrid: 4326);

        outcome.RepairedCount.Should().Be(1);
        outcome.SplitCount.Should().Be(splitCount);
    }

    [UnitTest]
    public void CreateWkb_CrossingPolygonThatIsInvalidOnlyInUnwrappedLongitudes_IsRejectedInStrictMode()
    {
        var service = CreateService(new ImportLimits { GeometryValidityMode = ValidationMode.Strict, SkipInvalidGeometry = true });
        var feature = new Feature(Geographic("POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0), (0 2, 5 2, 5 8, 0 8, 0 2))"), new AttributesTable());

        ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 4326).Skipped.Should().BeTrue();
    }

    [UnitTest]
    public void CreateWkb_PolygonWiderThanOneTurn_KeepsTheWholeMiddleBand()
    {
        var feature = new Feature(
            Geographic("POLYGON ((170 0, -90 0, 0 0, 90 0, -170 0, -170 10, 90 10, 0 10, -90 10, 170 10, 170 0))"), new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(CreateService(new ImportLimits()), feature, targetSrid: 4326);

        new WKBReader().Read(outcome.Wkb!).EnvelopeInternal.Width.Should().Be(360);
    }

    private const string WorldBox = "(-180 -90, 180 -90, 180 90, -180 90, -180 -90)";

    [UnitTheory]
    [InlineData($"POLYGON ({WorldBox})")]
    [InlineData("POLYGON ((-180 -90, 180 -90, 180 -60, -180 -60, -180 -90))")]
    [InlineData($"POLYGON ({WorldBox}, (10 10, 10 20, 20 20, 20 10, 10 10))")]
    [InlineData("MULTIPOLYGON (((-180 60, 180 60, 180 90, -180 90, -180 60)), ((0 0, 10 0, 10 10, 0 10, 0 0)))")]
    public void CreateWkb_PolygonFromMinus180To180_IsStoredAsWritten(string wkt)
    {
        foreach (var mode in new[] { ValidationMode.Strict, ValidationMode.Repair })
        {
            var geometry = Geographic(wkt);
            var service = CreateService(new ImportLimits { GeometryValidityMode = mode, SkipInvalidGeometry = true });

            var outcome = ImportedGeometry.CreateWkbWithTally(service, new Feature(geometry, new AttributesTable()), targetSrid: 4326);

            outcome.Skipped.Should().BeFalse(mode.ToString());
            outcome.RepairedCount.Should().Be(0, mode.ToString());
            new WKBReader().Read(outcome.Wkb!).EqualsTopologically(geometry).Should().BeTrue(mode.ToString());
        }
    }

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

    [UnitTest]
    public async Task ReadShapefile_CrossingPolygonThatIntersectsItself_IsRepairedAroundTheAntimeridian()
    {
        var outcome = await ImportShapeAsync([[(170, 0), (190, 10), (190, 0), (170, 10), (170, 0)]]);

        new WKBReader().Read(outcome.Wkb!).Area.Should().BeApproximately(100, 1e-6);
        outcome.RepairedCount.Should().Be(1);
        outcome.SplitCount.Should().Be(1);
    }

    private static async Task<WkbTallyOutcome> ImportShapeAsync((double X, double Y)[][] rings)
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(
            [.. rings.Select(ring => ring.Select(point => (point.X > 180 ? point.X - 360 : point.X, point.Y)).ToArray())]));
        shapefile.Rows.Add(["shape"]);
        var feature = (await shapefile.ReadFeaturesAsync(sourceSrid: 4326)).Should().ContainSingle().Subject;
        feature.Geometry!.SRID = 4326;
        return ImportedGeometry.CreateWkbWithTally(CreateService(new ImportLimits()), feature, targetSrid: 4326);
    }

    private static (double X, double Y)[] Clockwise(double west, double width)
        => [(west, 0), (west, 10), (west + width, 10), (west + width, 0), (west, 0)];

    private static (double X, double Y)[] Hole(double west)
        => [(west, 2), (west + 6, 2), (west + 6, 8), (west, 8), (west, 2)];

    [UnitTest]
    public void CreateWkb_BoxThatEndsAtTheAntimeridian_IsNotReportedAsSplit()
    {
        var feature = new Feature(Geographic("POLYGON ((170 0, -180 0, -180 10, 170 10, 170 0))"), new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(CreateService(new ImportLimits()), feature, targetSrid: 4326);

        outcome.SplitAtAntimeridian.Should().BeFalse();
        outcome.SplitCount.Should().Be(0);
        outcome.Warnings.Should().BeEmpty();
    }

    [UnitTest]
    public void CreateWkb_PolygonPast180Longitude_CountsTheSplitMadeByTheFit()
    {
        var feature = new Feature(Geographic("POLYGON ((170 0, 190 0, 190 10, 170 10, 170 0))"), new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(CreateService(new ImportLimits()), feature, targetSrid: 3857);

        outcome.FittedToWebMercatorCount.Should().Be(1);
        outcome.SplitAtAntimeridian.Should().BeTrue();
        outcome.SplitCount.Should().Be(1);
    }

    [UnitTest]
    public void CreateWkb_NormalNonCrossingPolygon_RemainsUntouchedWithNoSplitWarning()
    {
        var service = CreateService(new ImportLimits());
        var feature = new Feature(Geographic("POLYGON ((10 0, 20 0, 20 10, 10 10, 10 0))"), new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 4326);

        outcome.Skipped.Should().BeFalse();
        outcome.SplitAtAntimeridian.Should().BeFalse();
        outcome.RepairedCount.Should().Be(0);
        outcome.SplitCount.Should().Be(0);
        outcome.Warnings.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("POLYGON ((0 0, 10 86, 10 0, 0 86, 0 0))")]
    [InlineData("POLYGON ((170 0, 190 10, 190 0, 170 10, 170 0))")]
    public void CreateWkb_InvalidPolygonBeyondWebMercatorRange_ValidatedBeforeFitAndZeroFittedCountWhenRejected(string bowtieWkt)
    {
        var strictService = CreateService(new ImportLimits
        {
            GeometryValidityMode = ValidationMode.Strict,
            SkipInvalidGeometry = true,
        });
        var strictOutcome = ImportedGeometry.CreateWkbWithTally(
            strictService,
            new Feature(Geographic(bowtieWkt), new AttributesTable()),
            targetSrid: 3857);
        strictOutcome.Skipped.Should().BeTrue();
        strictOutcome.FittedToWebMercatorCount.Should().Be(0);
        strictOutcome.Warnings.Should().NotContain(w => w.Contains("Web Mercator", StringComparison.Ordinal));

        var repairService = CreateService(new ImportLimits
        {
            GeometryValidityMode = ValidationMode.Repair,
            SkipInvalidGeometry = true,
        });
        var repairOutcome = ImportedGeometry.CreateWkbWithTally(
            repairService,
            new Feature(Geographic(bowtieWkt), new AttributesTable()),
            targetSrid: 3857);
        repairOutcome.Skipped.Should().BeFalse();
        repairOutcome.RepairedCount.Should().Be(1);
        repairOutcome.FittedToWebMercatorCount.Should().Be(1);
        new WKBReader().Read(repairOutcome.Wkb!).IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void CreateWkb_FittedGeometryRejectedByRingLimit_DoesNotInflateFittedCount()
    {
        var service = CreateService(new ImportLimits { MaxRings = 1, SkipInvalidGeometry = true });
        var feature = new Feature(
            Geographic("POLYGON ((170 -20, 190 -20, 190 -10, 170 -10, 170 -20))"),
            new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 3857);

        outcome.Skipped.Should().BeTrue();
        outcome.FittedToWebMercatorCount.Should().Be(0);
        outcome.Warnings.Should().NotContain(w => w.Contains("Web Mercator", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData(1, 10_000_000)]
    [InlineData(10_000, 16)]
    public void CreateWkb_CutGeometryRejectedBySizeGate_PreservesOriginalFeatureGeometry(int maxRings, int maxWkbSize)
    {
        var service = CreateService(new ImportLimits
        {
            MaxRings = maxRings,
            MaxWkbSize = maxWkbSize,
            SkipInvalidGeometry = true,
        });
        var original = Geographic("POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0))");
        var feature = new Feature(original, new AttributesTable());

        var outcome = ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 4326);

        outcome.Skipped.Should().BeTrue();
        outcome.SplitCount.Should().Be(0);
        feature.Geometry.Should().BeSameAs(original);
    }

    private static Geometry Geographic(string wkt)
    {
        var geometry = new WKTReader().Read(wkt);
        geometry.SRID = 4326;
        return geometry;
    }

    private static StreamingFileImportService CreateService(ImportLimits limits)
        => new(
            new ThrowingConnectionProvider(),
            new NoopCrsDetectionService(),
            new TestFileFormatDetectionService(),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            limits: limits);
}
