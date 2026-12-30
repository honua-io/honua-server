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

// Valid polygons near the antimeridian and the poles, written in longitudes of -180 to 180, must be
// stored with the area they have in continuous longitudes, and never repaired.
public sealed class AntimeridianRandomShapeImportTests
{
    private const int ShapeCount = 400;
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);
    private static readonly StreamingFileImportService Service = new(
        new ThrowingConnectionProvider(),
        new NoopCrsDetectionService(),
        new TestFileFormatDetectionService(),
        new NoopPerformanceMonitor(),
        NullLogger<StreamingFileImportService>.Instance,
        limits: new ImportLimits { GeometryValidityMode = ValidationMode.Strict, SkipInvalidGeometry = true });

    [UnitTheory]
    [InlineData("equator")]
    [InlineData("north pole")]
    [InlineData("south pole")]
    public void CreateWkb_ValidPolygonNearTheAntimeridian_KeepsItsAreaUnrepaired(string place)
    {
        foreach (var shape in Shapes(place))
        {
            var written = shape.Copy();
            written.Apply(new WrapLongitudes());
            written.GeometryChanged();

            AssertStored(shape, new Feature(written, new AttributesTable()));
        }
    }

    [UnitTheory]
    [InlineData("equator")]
    [InlineData("north pole")]
    [InlineData("south pole")]
    public async Task ReadShapefile_ValidPolygonNearTheAntimeridian_KeepsItsAreaUnrepaired(string place)
    {
        var shapes = Shapes(place).ToList();
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        foreach (var shape in shapes)
        {
            shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord(
                Clockwise(shape.Shell), [.. Clockwise(shape.Holes[0]).Reverse()]));
            shapefile.Rows.Add(["shape"]);
        }

        var features = await shapefile.ReadFeaturesAsync(sourceSrid: 4326);

        features.Should().HaveCount(shapes.Count);
        for (var i = 0; i < shapes.Count; i++)
        {
            features[i].Geometry!.SRID = 4326;
            AssertStored(shapes[i], features[i]);
        }
    }

    [UnitTheory]
    [InlineData("equator")]
    [InlineData("north pole")]
    [InlineData("south pole")]
    public async Task ReadRings_ValidPolygonNearTheAntimeridian_KeepsItsAreaUnrepaired(string place)
    {
        foreach (var shape in Shapes(place))
        {
            (double X, double Y)[][] rings = [Clockwise(shape.Shell), [.. Clockwise(shape.Holes[0]).Reverse()]];
            foreach (var (_, feature) in await RingFormatFiles.ReadInEachFormatAsync(rings))
            {
                AssertStored(shape, feature);
            }
        }
    }

    private static void AssertStored(Polygon shape, IFeature feature)
    {
        var outcome = ImportedGeometry.CreateWkbWithTally(Service, feature, targetSrid: 4326);

        outcome.Skipped.Should().BeFalse(shape.AsText());
        outcome.RepairedCount.Should().Be(0, shape.AsText());
        var stored = new WKBReader().Read(outcome.Wkb!);
        stored.IsValid.Should().BeTrue(shape.AsText());
        stored.Area.Should().BeApproximately(shape.Area, 1e-6, shape.AsText());
        var crosses = shape.EnvelopeInternal.MinX < 180 && shape.EnvelopeInternal.MaxX > 180;
        outcome.SplitCount.Should().Be(crosses ? 1 : 0, shape.AsText());
    }

    private static IEnumerable<Polygon> Shapes(string place)
    {
        var random = new Random(12360);
        for (var i = 0; i < ShapeCount; i++)
        {
            var center = new Coordinate(180 + ((random.NextDouble() - 0.5) * 30), 0);
            var shell = Star(random, center, (4, 14));
            var hole = Star(random, center, (0.5, 2));
            var shift = place switch
            {
                "north pole" => 90 - shell.EnvelopeInternal.MaxY,
                "south pole" => -90 - shell.EnvelopeInternal.MinY,
                _ => 0,
            };
            yield return Factory.CreatePolygon(Shift(shell, shift), [Shift(hole, shift)]);
        }
    }

    // The angle between two corners stays below 96 degrees, so a shell with corners at least 4 from
    // the center stays more than 2.6 from it and always holds the hole.
    private static LinearRing Star(Random random, Coordinate center, (double Min, double Max) radius)
    {
        var corners = random.Next(6, 16);
        var ring = new Coordinate[corners + 1];
        for (var i = 0; i < corners; i++)
        {
            var angle = 2 * Math.PI * (i + (0.6 * random.NextDouble())) / corners;
            var length = radius.Min + ((radius.Max - radius.Min) * random.NextDouble());
            ring[i] = new Coordinate(center.X + (length * Math.Cos(angle)), center.Y + (length * Math.Sin(angle)));
        }

        ring[corners] = ring[0].Copy();
        return Factory.CreateLinearRing(ring);
    }

    private static LinearRing Shift(LinearRing ring, double north)
        => Factory.CreateLinearRing([.. ring.Coordinates.Select(point => new Coordinate(point.X, Math.Clamp(point.Y + north, -90, 90)))]);

    private static (double X, double Y)[] Clockwise(LinearRing ring)
    {
        var points = ring.Coordinates.Select(point => (Wrap(point.X), point.Y));
        return [.. ring.IsCCW ? points.Reverse() : points];
    }

    private static double Wrap(double longitude) => longitude > 180 ? longitude - 360 : longitude;

    private sealed class WrapLongitudes : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i) => seq.SetOrdinate(i, Ordinate.X, Wrap(seq.GetX(i)));
    }
}
