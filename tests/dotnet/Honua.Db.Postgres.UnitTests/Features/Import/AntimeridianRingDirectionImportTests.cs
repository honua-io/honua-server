// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

// FileGDB and GeoServices JSON mark shells and holes by ring direction, as a shapefile does.
public sealed class AntimeridianRingDirectionImportTests
{
    [UnitTheory]
    [MemberData(nameof(AntimeridianShapefileImportTests.CrossingShapefileRings), MemberType = typeof(AntimeridianShapefileImportTests))]
    public async Task ReadRings_ValidCrossingPolygon_IsStoredWithItsHolesAndNotRepaired(
        string shape, (double X, double Y)[][] rings, double area)
    {
        foreach (var (source, outcome) in await ImportInEachFormatAndModeAsync(rings))
        {
            AssertStored(outcome, area, $"{shape}, {source}");
            outcome.SplitCount.Should().Be(1, $"{shape}, {source}");
        }
    }

    [UnitTheory]
    [MemberData(nameof(AntimeridianShapefileImportTests.CoastlineShapefileRings), MemberType = typeof(AntimeridianShapefileImportTests))]
    [MemberData(nameof(AntimeridianShapefileImportTests.MaskShapefileRings), MemberType = typeof(AntimeridianShapefileImportTests))]
    [MemberData(nameof(AntimeridianShapefileImportTests.FullWidthShapefileRings), MemberType = typeof(AntimeridianShapefileImportTests))]
    public async Task ReadRings_CoastlineOrMask_IsStoredWithItsHoles(string shape, (double X, double Y)[][] rings, double area)
    {
        foreach (var (source, outcome) in await ImportInEachFormatAndModeAsync(rings))
        {
            AssertStored(outcome, area, $"{shape}, {source}");
        }
    }

    [UnitTheory]
    [MemberData(nameof(AntimeridianShapefileImportTests.CrossingShapefileRings), MemberType = typeof(AntimeridianShapefileImportTests))]
    [MemberData(nameof(AntimeridianShapefileImportTests.MaskShapefileRings), MemberType = typeof(AntimeridianShapefileImportTests))]
    public async Task ReadGeoServicesJson_AllRingsInOneDirection_NestsTheHolesByContainment(
        string shape, (double X, double Y)[][] rings, double area)
    {
        foreach (var clockwise in new[] { true, false })
        {
            var oneDirection = rings.Select(ring => IsClockwise(ring) == clockwise ? ring : [.. ring.Reverse()]).ToArray();
            var (_, feature) = (await RingFormatFiles.ReadInEachFormatAsync(Wrap(oneDirection))).Single(read => read.Format == "GeoServices JSON");

            AssertStored(Import(feature, ValidationMode.Strict), area, $"{shape}, clockwise: {clockwise}");
        }
    }

    private static void AssertStored(WkbTallyOutcome outcome, double area, string source)
    {
        outcome.Skipped.Should().BeFalse(source);
        outcome.RepairedCount.Should().Be(0, source);
        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.IsValid.Should().BeTrue(source);
        stored.Area.Should().BeApproximately(area, 1e-6, source);
    }

    private static async Task<List<(string Source, WkbTallyOutcome Outcome)>> ImportInEachFormatAndModeAsync((double X, double Y)[][] rings)
    {
        var outcomes = new List<(string, WkbTallyOutcome)>();
        foreach (var mode in new[] { ValidationMode.Repair, ValidationMode.Strict })
        {
            foreach (var (format, feature) in await RingFormatFiles.ReadInEachFormatAsync(Wrap(rings)))
            {
                outcomes.Add(($"{format}, {mode}", Import(feature, mode)));
            }
        }

        return outcomes;
    }

    private static WkbTallyOutcome Import(IFeature feature, ValidationMode mode)
    {
        var service = new StreamingFileImportService(
            new ThrowingConnectionProvider(),
            new NoopCrsDetectionService(),
            new TestFileFormatDetectionService(),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            limits: new ImportLimits { GeometryValidityMode = mode, SkipInvalidGeometry = true });
        return ImportedGeometry.CreateWkbWithTally(service, feature, targetSrid: 4326);
    }

    private static bool IsClockwise((double X, double Y)[] ring)
        => ring.Zip(ring.Skip(1), static (start, end) => (end.X - start.X) * (end.Y + start.Y)).Sum() > 0;

    private static (double X, double Y)[][] Wrap((double X, double Y)[][] rings)
        => [.. rings.Select(ring => ring.Select(point => (point.X > 180 ? point.X - 360 : point.X, point.Y)).ToArray())];
}
