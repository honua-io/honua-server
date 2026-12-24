// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed partial class OgcFeaturesGeometryServicesTests(ITestOutputHelper output)
{
    [UnitTheory]
    [InlineData(AxisOrder.EastNorth, "[[1.13,-3.38,3,4,5],[6,7,8,9,10]]")]
    [InlineData(AxisOrder.NorthEast, "[[-3.38,1.13,3,4,5],[7,6,8,9,10]]")]
    public void ConvertGeoJsonToSimpleGeometry_RoundsAndPreservesAdditionalOrdinates(AxisOrder axisOrder, string expected)
    {
        var sut = CreateSut(new LimitsOptions { Geometry = new GeometryLimits { MaxCoordinatePrecision = 2 } });
        var geometry = sut.ConvertGeoJsonToSimpleGeometry(
            """{"type":"LineString","coordinates":[[1.125,-3.375,3,4,5],[6,7,8,9,10]]}""", axisOrder);

        geometry.Should().NotBeNull();
        geometry!.CoordinatesJson.Should().Be(expected);
    }

    [UnitTest]
    public void ConvertGeoJsonToSimpleGeometry_LargeLineStaysWithinAllocationBudget()
    {
        const int vertices = 10_000;
        const int iterations = 10;
        var line = """{"type":"LineString","coordinates":[""" +
            string.Join(",", Enumerable.Range(0, vertices).Select(i => i % 2 == 0 ? "[12.125,34.375]" : "[12.5,34.5]")) + "]}";
        var sut = CreateSut();
        for (var warmup = 0; warmup < 3; warmup++)
        {
            sut.ConvertGeoJsonToSimpleGeometry(line, AxisOrder.NorthEast).Should().NotBeNull();
        }

        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            GC.KeepAlive(sut.ConvertGeoJsonToSimpleGeometry(line, AxisOrder.NorthEast));
        }

        var allocated = (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
        output.WriteLine($"Encoded line of {vertices} vertices: {allocated} bytes/conversion");
        // Allocating an ordinate list for each vertex used 1.71 MB for this line.
        allocated.Should().BeLessThan(1_300_000, "writing a position should avoid allocating an ordinate list");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ConvertGeoJsonToSimpleGeometry_WithNorthEastAxis_SwapsCoordinates()
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry(
            """{"type":"Point","coordinates":[-122.5,37.5]}""",
            AxisOrder.NorthEast);

        result.Should().NotBeNull();
        result!.Type.Should().Be("Point");

        using var coordinates = JsonDocument.Parse(result.CoordinatesJson!);
        var values = coordinates.RootElement.EnumerateArray().ToArray();
        values[0].GetDouble().Should().Be(37.5);
        values[1].GetDouble().Should().Be(-122.5);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ConvertGeoJsonToSimpleGeometry_WithInvalidJson_ReturnsNull()
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry("{\"type\":\"Point\",\"coordinates\":", AxisOrder.EastNorth);

        result.Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ConvertGeoJsonToSimpleGeometry_WithMissingCoordinates_ReturnsNull()
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry("""{"type":"Point"}""", AxisOrder.EastNorth);

        result.Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ConvertGeoJsonToSimpleGeometry_WithMalformedCoordinates_ReturnsNull()
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry(
            """{"type":"Point","coordinates":"invalid"}""",
            AxisOrder.EastNorth);

        result.Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ConvertGeoJsonToSimpleGeometry_WithMalformedGeometryCollection_ReturnsNull()
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry(
            """{"type":"GeometryCollection","geometries":[{"type":"Point"}]}""",
            AxisOrder.EastNorth);

        result.Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ConvertGeoJsonToSimpleGeometry_WithEmptyGeometryCollection_ReturnsGeometryCollection()
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry(
            """{"type":"GeometryCollection","geometries":[]}""",
            AxisOrder.EastNorth);

        result.Should().NotBeNull();
        result!.Type.Should().Be("GeometryCollection");
        result.GeometriesJson.Should().Be("[]");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"type":"LineString","coordinates":[[0,0]]}""")]
    [InlineData("""{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,1]]]}""")]
    [InlineData("""{"type":"Polygon","coordinates":[[[0,0],[1,0],[0,0]]]}""")]
    public void ConvertGeoJsonToSimpleGeometry_WithInvalidTopology_ReturnsNull(string geoJson)
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry(geoJson, AxisOrder.EastNorth);

        result.Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ConvertGeoJsonToSimpleGeometry_WithEastNorthAxis_ReusesRoundedCoordinates()
    {
        var sut = CreateSut();

        var result = sut.ConvertGeoJsonToSimpleGeometry(
            """{"type":"Point","coordinates":[-122.123456789,37.987654321]}""",
            AxisOrder.EastNorth);

        result.Should().NotBeNull();
        result!.Type.Should().Be("Point");
        result.CoordinatesJson.Should().Be("[-122.12345679,37.98765432]");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void TryCreateWkbFromGeoJson_WithTooManyVertices_NamesTheCountAndTheLimit()
    {
        var sut = CreateSut();
        var coordinates = string.Join(",", Enumerable.Range(0, 50_001).Select(i => $"[{i},0]"));
        var geometry = new SimpleGeoJsonGeometry
        {
            Type = "LineString",
            CoordinatesJson = $"[{coordinates}]"
        };

        var result = sut.TryCreateWkbFromGeoJson(geometry, 4326);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Be("Geometry has 50,001 vertices, exceeds maximum allowed (50,000)");
    }

    [UnitTheory]
    [InlineData(AxisOrder.EastNorth)]
    [InlineData(AxisOrder.NorthEast)]
    public void ConvertWkbToSimpleGeometry_ReusedReaderMatchesFreshReadersAcrossFormats(AxisOrder axisOrder)
    {
        var sut = CreateSut();
        var textReader = new WKTReader();
        var formats = new[]
        {
            "POINT (-122.123456789 37.987654321)",
            "POINT Z (10 20 30)",
            "POINT M (40 50 60)",
            "POINT ZM (1 2 3 4)",
            "POINT EMPTY",
            "LINESTRING (1 2, 3 4)",
            "POLYGON ((0 0, 4 0, 4 4, 0 0))",
            "GEOMETRYCOLLECTION (POINT (5 6), LINESTRING (7 8, 9 10))",
            "GEOMETRYCOLLECTION EMPTY"
        };
        foreach (var byteOrder in new[] { ByteOrder.BigEndian, ByteOrder.LittleEndian })
        {
            foreach (var includeSrid in new[] { true, false })
            {
                // codeql[cs/linq/missed-select]: asserts parser isolation for every endian, SRID and format variant
                foreach (var wkt in formats)
                {
                    var geometry = textReader.Read(wkt);
                    geometry.SRID = includeSrid ? 3857 : 4326;
                    var wkb = new WKBWriter(byteOrder, includeSrid, true, true).Write(geometry);
                    var expected = CreateSut().ConvertWkbToSimpleGeometry(wkb, axisOrder);
                    sut.ConvertWkbToSimpleGeometry(wkb, axisOrder).Should().BeEquivalentTo(expected,
                        "parser state must not leak between endian, SRID, dimension or geometry variants");
                }
            }
        }
    }

    [UnitTest]
    public void ConvertWkbToSimpleGeometry_MalformedThenValid_DoesNotRetainParserState()
    {
        var sut = CreateSut();
        var wkb = new WKBWriter(ByteOrder.BigEndian, true, true, true)
            .Write(new WKTReader().Read("POINT ZM (1 2 3 4)"));
        Action malformed = () => sut.ConvertWkbToSimpleGeometry(wkb[..^1], AxisOrder.EastNorth);
        malformed.Should().Throw<Exception>();
        sut.ConvertWkbToSimpleGeometry(null, AxisOrder.EastNorth).Should().BeNull();
        sut.ConvertWkbToSimpleGeometry([], AxisOrder.EastNorth).Should().BeNull();
        var valid = new WKBWriter(ByteOrder.LittleEndian).Write(new WKTReader().Read("POINT (5 6)"));
        sut.ConvertWkbToSimpleGeometry(valid, AxisOrder.NorthEast).Should().BeEquivalentTo(
            CreateSut().ConvertWkbToSimpleGeometry(valid, AxisOrder.NorthEast));
    }

    [UnitTest]
    public void ConvertWkbToSimpleGeometry_WithNorthEastAxis_NormalizesRingsBeforeAxisSwap()
    {
        var sut = CreateSut();
        // CW and CCW square in (lon, lat) space must both normalize to CCW in (lon, lat) space
        // BEFORE axes are swapped to (lat, lon) for NorthEast output.
        var cwInLonLat = new WKBWriter().Write(new WKTReader().Read("POLYGON ((10 20, 10 30, 15 30, 15 20, 10 20))"));
        var ccwInLonLat = new WKBWriter().Write(new WKTReader().Read("POLYGON ((10 20, 15 20, 15 30, 10 30, 10 20))"));

        var fromCw = sut.ConvertWkbToSimpleGeometry(cwInLonLat, AxisOrder.NorthEast);
        var fromCcw = sut.ConvertWkbToSimpleGeometry(ccwInLonLat, AxisOrder.NorthEast);

        fromCw.Should().NotBeNull();
        fromCcw.Should().NotBeNull();
        fromCw!.CoordinatesJson.Should().Be(fromCcw!.CoordinatesJson);
        // First two vertices of CCW in (lon, lat): (10,20) -> (15,20), which after swap to (lat, lon) is [20,10],[20,15]
        fromCw.CoordinatesJson.Should().Be("[[[20.0,10.0],[20.0,15.0],[30.0,15.0],[30.0,10.0],[20.0,10.0]]]");
    }

    [UnitTheory]
    [InlineData(AxisOrder.EastNorth, ByteOrder.BigEndian, "POINT (-1.125 3.375)")]
    [InlineData(AxisOrder.NorthEast, ByteOrder.LittleEndian, "POINT (-1.125 3.375)")]
    [InlineData(AxisOrder.NorthEast, ByteOrder.BigEndian, "POINT (20 10)")]
    [InlineData(AxisOrder.EastNorth, ByteOrder.LittleEndian, "POINT (-0 10)")]
    [InlineData(AxisOrder.NorthEast, ByteOrder.LittleEndian, "POINT (-0.001 9.999)")]
    public void TryWriteWkbPoint_MatchesMaterializedRoundingAndAxisOrder(
        AxisOrder axisOrder, ByteOrder byteOrder, string wkt)
    {
        var sut = CreateSut(new LimitsOptions { Geometry = new GeometryLimits { MaxCoordinatePrecision = 2 } });
        var wkb = new WKBWriter(byteOrder).Write(new WKTReader().Read(wkt));
        using var bytes = new MemoryStream();
        using var writer = new Utf8JsonWriter(bytes);

        sut.TryWriteWkbPoint(writer, wkb, axisOrder).Should().BeTrue();
        writer.Flush();

        var materialized = sut.ConvertWkbToSimpleGeometry(wkb, axisOrder)!;
        using var expected = JsonDocument.Parse(materialized.CoordinatesJson!);
        using var actual = JsonDocument.Parse(bytes.ToArray());
        actual.RootElement.GetProperty("coordinates").EnumerateArray().Select(c => c.GetDouble())
            .Should().Equal(expected.RootElement.EnumerateArray().Select(c => c.GetDouble()));
    }

    [UnitTheory]
    [InlineData("POINT Z (1 2 3)")]
    [InlineData("POINT M (1 2 3)")]
    [InlineData("POINT ZM (1 2 3 4)")]
    [InlineData("LINESTRING (1 2, 3 4)")]
    public void TryWriteWkbPoint_LeavesOtherGeometriesForMaterialization(string wkt)
    {
        var geometry = new WKTReader().Read(wkt);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, false, true, true).Write(geometry);
        using var writer = new Utf8JsonWriter(Stream.Null);

        CreateSut().TryWriteWkbPoint(writer, wkb, AxisOrder.EastNorth).Should().BeFalse();
        writer.BytesPending.Should().Be(0);
    }

    private static OgcFeaturesGeometryServices CreateSut(LimitsOptions? limits = null)
        => new(
            new Honua.Infrastructure.Services.GeometryService(Options.Create(limits ?? new LimitsOptions())),
            new IdentityCoordinateTransformService(),
            Options.Create(limits ?? new LimitsOptions()));

    private sealed class IdentityCoordinateTransformService : ICoordinateTransformService
    {
        public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
            double minX,
            double minY,
            double maxX,
            double maxY,
            int fromSrid,
            int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double MinX, double MinY, double MaxX, double MaxY)?>((minX, minY, maxX, maxY));

        public ValueTask<(double X, double Y)?> TransformPointAsync(
            double x,
            double y,
            int fromSrid,
            int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double X, double Y)?>((x, y));
    }
}
