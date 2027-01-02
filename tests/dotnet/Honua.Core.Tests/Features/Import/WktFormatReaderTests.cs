// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Features.Import;

public sealed class WktFormatReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PlainWkt_ParsesFeatures()
    {
        var features = await ReadAllAsync("""
            POINT(-122.4194 37.7749)
            LINESTRING(0 0, 1 1)
            """);

        features.Should().HaveCount(2);
        features[0].Geometry.Should().BeOfType<Point>();
        features[1].Geometry.Should().BeOfType<LineString>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_EwktWithSridPrefix_ParsesFeatureAndHonoursSrid()
    {
        // A .wkt file exported with the standard PostGIS "SRID=<n>;" prefix must yield its
        // features even though the bare WKTReader cannot parse EWKT.
        var features = await ReadAllAsync("SRID=4326;POINT(-122.4194 37.7749)");

        features.Should().ContainSingle();
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.SRID.Should().Be(4326);
        point.X.Should().BeApproximately(-122.4194, 1e-6);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_BlankLinesAfterKeyword_AreReadInLinearMemory()
    {
        // Memory stays proportional to the file however many blank lines it holds.
        var wkt = "POINT" + new string('\n', 100_000) + "(1 2)";
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        var features = await ReadAllAsync(wkt);

        features.Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>().Which.X.Should().Be(1);
        (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore).Should().BeLessThan(1_000_000_000);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MultiLineGeometry_ParsesSingleFeature()
    {
        // A single geometry pretty-printed across several lines must be accumulated
        // before parsing rather than parsed (and dropped) line-by-line.
        var features = await ReadAllAsync("""
            POLYGON((
                0 0,
                0 1,
                1 1,
                1 0,
                0 0
            ))
            """);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeOfType<Polygon>();
        features[0].Geometry!.Coordinates.Should().HaveCount(5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_WkbHexLine_ParsesFeature()
    {
        var expected = new Point(-122.4194, 37.7749) { SRID = 4326 };
        var writer = new WKBWriter { Strict = false, HandleSRID = true };
        var hex = Convert.ToHexString(writer.Write(expected));

        var features = await ReadAllAsync(hex);

        features.Should().ContainSingle();
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-122.4194, 1e-6);
        point.SRID.Should().Be(4326);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnparseableRecord_IsRecordedInDiagnostics()
    {
        // Unparseable content must not be swallowed silently — the record is skipped
        // but counted so the import pipeline can surface a warning.
        var diagnostics = new WktGeometryDiagnostics();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            POINT(-122.4194 37.7749)
            not-a-geometry
            LINESTRING(0 0, 1 1)
            """));

        var features = new List<IFeature>();
        await foreach (var feature in WktFormatReader.ReadStreamingAsync(stream, diagnostics, CancellationToken.None))
        {
            features.Add(feature);
        }

        features.Should().HaveCount(2);
        diagnostics.UnparseableRecords.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_AllValidRecords_RecordsNoDiagnostics()
    {
        var diagnostics = new WktGeometryDiagnostics();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            POINT(-122.4194 37.7749)

            LINESTRING(0 0, 1 1)
            """));

        await foreach (var _ in WktFormatReader.ReadStreamingAsync(stream, diagnostics, CancellationToken.None))
        {
            // Intentionally empty: draining the stream is the point of the test —
            // `diagnostics` is populated as a side effect and asserted below.
        }

        diagnostics.UnparseableRecords.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnmatchedOpenParenExceedingCap_ThrowsInvalidDataException()
    {
        var sb = new StringBuilder("POLYGON((\n");
        for (var i = 0; i < 64; i++)
        {
            sb.Append("1234567890 1234567890,\n");
        }

        var act = async () =>
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
            var options = new WktReadOptions { MaxRecordBytes = 256 };
            await foreach (var feature in WktFormatReader.ReadStreamingAsync(stream, options, CancellationToken.None))
            {
                _ = feature;
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*exceeds maximum size limit*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_SingleLineWithoutNewlinesExceedingCap_ThrowsInvalidDataException()
    {
        var oversizedLine = "POINT(" + new string('1', 512) + " 2)";

        var act = async () =>
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(oversizedLine));
            var options = new WktReadOptions { MaxRecordBytes = 128 };
            await foreach (var feature in WktFormatReader.ReadStreamingAsync(stream, options, CancellationToken.None))
            {
                _ = feature;
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*exceeds maximum size limit*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MultiLineWithOpeningParenOnNextLine_ParsesAllFeatures()
    {
        var content = """
            POINT
            (1 2)
            POLYGON
            ((0 0, 1 0, 1 1, 0 1, 0 0))
            SRID=4326;
            POINT (3 4)
            not valid wkt
            POINT (5 6)
            """;

        var features = await ReadAllAsync(content);

        features.Should().HaveCount(4);
        features[0].Geometry.GeometryType.Should().Be("Point");
        features[0].Geometry.Coordinate.X.Should().Be(1);
        features[1].Geometry.GeometryType.Should().Be("Polygon");
        features[2].Geometry.GeometryType.Should().Be("Point");
        features[2].Geometry.SRID.Should().Be(4326);
        features[3].Geometry.Coordinate.X.Should().Be(5);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("LINESTRING(\uFFFD0 0, 1 1)")]
    [InlineData("POINT(1 \u0662)")]
    public async Task ReadStreamingAsync_CharacterOutsideLatin1_SkipsOnlyThatRecord(string damaged)
    {
        var features = await ReadAllAsync($"{damaged}\nPOINT (5 6)");

        features.Should().ContainSingle().Which.Geometry.Coordinate.X.Should().Be(5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnclosedPolygonFollowedByValidPoints_ReportsOnlyBrokenRecordAndImportsLaterFeatures()
    {
        var diagnostics = new WktGeometryDiagnostics();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            POLYGON((0 0, 1 0, 1 1, 0 0)
            POINT(1 2)
            SRID=4326;POINT(3 4)
            """));

        var features = new List<IFeature>();
        await foreach (var feature in WktFormatReader.ReadStreamingAsync(stream, diagnostics, CancellationToken.None))
        {
            features.Add(feature);
        }

        features.Should().HaveCount(2);
        features[0].Geometry.Should().BeOfType<Point>().Which.X.Should().Be(1);
        features[1].Geometry.Should().BeOfType<Point>().Which.X.Should().Be(3);
        features[1].Geometry!.SRID.Should().Be(4326);
        diagnostics.UnparseableRecords.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MultiLineGeometryCollection_PreservesAllMemberGeometries()
    {
        var diagnostics = new WktGeometryDiagnostics();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            GEOMETRYCOLLECTION(
              POINT(1 2),
              LINESTRING(0 0, 1 1)
            )
            """));

        var features = new List<IFeature>();
        await foreach (var feature in WktFormatReader.ReadStreamingAsync(stream, diagnostics, CancellationToken.None))
        {
            features.Add(feature);
        }

        var collection = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<GeometryCollection>().Subject;
        collection.NumGeometries.Should().Be(2);
        diagnostics.UnparseableRecords.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_LineWithOneVertexPerLine_DoesNotCopyTheRecordForEveryLine()
    {
        const int vertices = 60_000;
        var ring = string.Join(",\n", Enumerable.Range(0, vertices).Select(static i => $"{i} {i % 7}"));
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        var features = await ReadAllAsync($"LINESTRING(\n{ring}\n)");

        features.Should().ContainSingle().Which.Geometry.NumPoints.Should().Be(vertices);
        (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore).Should().BeLessThan(500_000_000);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MultiLineCurveWithTaggedMembers_StaysOneRecord()
    {
        var diagnostics = new WktGeometryDiagnostics();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            CURVEPOLYGON(
            COMPOUNDCURVE((0 0, 2 0),
            CIRCULARSTRING(2 0, 1 1, 0 0)))
            POINT(1 2)
            """));

        var features = new List<IFeature>();
        await foreach (var feature in WktFormatReader.ReadStreamingAsync(stream, diagnostics, CancellationToken.None))
        {
            features.Add(feature);
        }

        features[^1].Geometry.Should().BeOfType<Point>().Which.X.Should().Be(1);
        (features.Count + diagnostics.UnparseableRecords).Should().Be(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnclosedRecordBeforeJoinedDimensionKeywords_KeepsTheLaterRecords()
    {
        var features = await ReadAllAsync("POLYGONZ((0 0 1, 1 0 1\nPOINTZ(1 2 3)\nPOINTZ(4 5 6)");

        features.Select(static feature => feature.Geometry).OfType<Point>()
            .Select(static point => point.X).Should().Equal(1d, 4d);
    }

    private static async Task<List<IFeature>> ReadAllAsync(string content)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var features = new List<IFeature>();
        await foreach (var feature in WktFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }
}
