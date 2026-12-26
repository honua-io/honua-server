// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class GeometryProcessorLineDirectionIntegrationTests(PostgresFixture fixture)
{
    private const string LineWkt = "LINESTRING(11.5 1, 12.5 2, 13.5 3)";
    private const string MultiLineWkt = "MULTILINESTRING((21.5 1, 22.5 2), (23.5 3, 24.5 4))";
    private const string CollectionWkt =
        "GEOMETRYCOLLECTION(POINT(31.5 1), LINESTRING(32.5 2, 33.5 3, 34.5 4), POLYGON((40 0, 40 9, 49 9, 40 0)))";
    private const string ClockwisePolygonWithCcwHoleWkt =
        "POLYGON((0 0, 0 10, 10 10, 10 0, 0 0), (2 2, 8 2, 8 8, 2 8, 2 2))";

    private static readonly (double X, double Y)[] LineVertices = [(11.5, 1), (12.5, 2), (13.5, 3)];
    private static readonly (double X, double Y)[] FirstMultiLinePart = [(21.5, 1), (22.5, 2)];
    private static readonly (double X, double Y)[] SecondMultiLinePart = [(23.5, 3), (24.5, 4)];
    private static readonly (double X, double Y)[] CollectionLineVertices = [(32.5, 2), (33.5, 3), (34.5, 4)];

    private static readonly GeometryProcessor Processor = new(geoJsonTextPrecision: 8);
    private static readonly FeatureQuery EastNorthQuery = new()
    {
        SpatialReferenceSrid = 4326,
        OutputAxisOrder = AxisOrder.EastNorth
    };

    [Theory]
    [InlineData("geojson")]
    [InlineData("gml")]
    [InlineData("kml")]
    public async Task EncodedGeometryExpression_LineString_KeepsStoredVertexOrder(string format)
    {
        var payload = await EvaluateAsync(format, LineWkt);

        ReadFirstLine(format, payload).Should().Equal(LineVertices);
    }

    [Theory]
    [InlineData("geojson")]
    [InlineData("gml")]
    [InlineData("kml")]
    public async Task EncodedGeometryExpression_MultiLineString_KeepsStoredVertexOrder(string format)
    {
        var payload = await EvaluateAsync(format, MultiLineWkt);

        var parts = ReadLines(format, payload);
        parts.Should().HaveCount(2);
        parts[0].Should().Equal(FirstMultiLinePart);
        parts[1].Should().Equal(SecondMultiLinePart);
    }

    [Theory]
    [InlineData("geojson")]
    [InlineData("gml")]
    public async Task EncodedGeometryExpression_GeometryCollection_KeepsLineOrderAndOrientsPolygonCcw(string format)
    {
        var payload = await EvaluateAsync(format, CollectionWkt);

        ReadLines(format, payload).Should().ContainSingle().Which.Should().Equal(CollectionLineVertices);
        var rings = ReadRings(format, payload);
        rings.Should().ContainSingle();
        SignedArea(rings[0]).Should().BeGreaterThan(0, "the polygon exterior ring must be counter-clockwise");
    }

    [Theory]
    [InlineData("geojson")]
    [InlineData("gml")]
    [InlineData("kml")]
    public async Task EncodedGeometryExpression_PolygonWithHole_OrientsExteriorCcwAndHoleCw(string format)
    {
        var payload = await EvaluateAsync(format, ClockwisePolygonWithCcwHoleWkt);

        var rings = ReadRings(format, payload);
        rings.Should().HaveCount(2);
        SignedArea(rings[0]).Should().BeGreaterThan(0, "the exterior ring must be counter-clockwise");
        SignedArea(rings[1]).Should().BeLessThan(0, "the interior ring must be clockwise");
    }

    private async Task<string> EvaluateAsync(string format, string wkt)
    {
        var expression = format switch
        {
            "geojson" => Processor.GetGeometryGeoJsonExpression(CoreGeometryStorageType.Geometry, EastNorthQuery),
            "gml" => Processor.GetGeometryGmlExpression(CoreGeometryStorageType.Geometry, EastNorthQuery),
            "kml" => Processor.GetGeometryKmlExpression(CoreGeometryStorageType.Geometry, EastNorthQuery),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };

        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {expression}
            FROM (VALUES (1, 1, ST_GeomFromText(@wkt, 4326))) AS f(
                {DatabaseSchema.LayerIdColumn},
                {DatabaseSchema.ObjectIdColumn},
                {FeatureQueryEncoding.GeometryColumn})
            """;
        command.Parameters.AddWithValue("wkt", wkt);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static (double X, double Y)[] ReadFirstLine(string format, string payload)
        => ReadLines(format, payload).Should().ContainSingle().Subject;

    private static List<(double X, double Y)[]> ReadLines(string format, string payload) => format switch
    {
        "geojson" => ReadGeoJsonLines(payload),
        "gml" => ReadGmlLines(payload),
        "kml" => ReadKmlLines(payload),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
    };

    private static List<(double X, double Y)[]> ReadRings(string format, string payload) => format switch
    {
        "geojson" => ReadGeoJsonRings(payload),
        "gml" => ReadGmlRings(payload),
        "kml" => ReadKmlRings(payload),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
    };

    private static List<(double X, double Y)[]> ReadGeoJsonLines(string payload)
    {
        var lines = new List<(double X, double Y)[]>();
        using var document = JsonDocument.Parse(payload);
        CollectGeoJsonLines(document.RootElement, lines);
        return lines;
    }

    private static void CollectGeoJsonLines(JsonElement element, List<(double X, double Y)[]> lines)
    {
        switch (element.GetProperty("type").GetString())
        {
            case "LineString":
                lines.Add(ParseGeoJsonCoords(element.GetProperty("coordinates")));
                break;
            case "MultiLineString":
                foreach (var part in element.GetProperty("coordinates").EnumerateArray())
                {
                    lines.Add(ParseGeoJsonCoords(part));
                }
                break;
            case "GeometryCollection":
                foreach (var child in element.GetProperty("geometries").EnumerateArray())
                {
                    CollectGeoJsonLines(child, lines);
                }
                break;
        }
    }

    private static List<(double X, double Y)[]> ReadGeoJsonRings(string payload)
    {
        var rings = new List<(double X, double Y)[]>();
        using var document = JsonDocument.Parse(payload);
        CollectGeoJsonRings(document.RootElement, rings);
        return rings;
    }

    private static void CollectGeoJsonRings(JsonElement element, List<(double X, double Y)[]> rings)
    {
        switch (element.GetProperty("type").GetString())
        {
            case "Polygon":
                foreach (var ring in element.GetProperty("coordinates").EnumerateArray())
                {
                    rings.Add(ParseGeoJsonCoords(ring));
                }
                break;
            case "GeometryCollection":
                foreach (var child in element.GetProperty("geometries").EnumerateArray())
                {
                    CollectGeoJsonRings(child, rings);
                }
                break;
        }
    }

    private static (double X, double Y)[] ParseGeoJsonCoords(JsonElement coords)
        => coords.EnumerateArray()
            .Select(point => (point[0].GetDouble(), point[1].GetDouble()))
            .ToArray();

    private static List<(double X, double Y)[]> ReadGmlLines(string payload)
        => ParseGmlFragment(payload)
            .Descendants()
            .Where(element => element.Name.LocalName is "LineString" or "LineStringSegment")
            .Select(line => ParseGmlPosList(line.Descendants().Single(node => node.Name.LocalName == "posList").Value))
            .ToList();

    private static List<(double X, double Y)[]> ReadGmlRings(string payload)
        => ParseGmlFragment(payload)
            .Descendants()
            .Where(element => element.Name.LocalName == "LinearRing")
            .Select(ring => ParseGmlPosList(ring.Descendants().Single(node => node.Name.LocalName == "posList").Value))
            .ToList();

    private static XDocument ParseGmlFragment(string payload)
        => XDocument.Parse($"<root xmlns:gml=\"http://www.opengis.net/gml/3.2\">{payload}</root>");

    private static (double X, double Y)[] ParseGmlPosList(string text)
    {
        var numbers = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => double.Parse(token, CultureInfo.InvariantCulture))
            .ToArray();
        var vertices = new (double X, double Y)[numbers.Length / 2];
        for (var i = 0; i < vertices.Length; i++)
        {
            vertices[i] = (numbers[i * 2], numbers[i * 2 + 1]);
        }

        return vertices;
    }

    private static List<(double X, double Y)[]> ReadKmlLines(string payload)
        => XDocument.Parse(payload)
            .Descendants()
            .Where(element => element.Name.LocalName == "LineString")
            .Select(line => ParseKmlCoordinates(line.Descendants().Single(node => node.Name.LocalName == "coordinates").Value))
            .ToList();

    private static List<(double X, double Y)[]> ReadKmlRings(string payload)
        => XDocument.Parse(payload)
            .Descendants()
            .Where(element => element.Name.LocalName == "LinearRing")
            .Select(ring => ParseKmlCoordinates(ring.Descendants().Single(node => node.Name.LocalName == "coordinates").Value))
            .ToList();

    private static (double X, double Y)[] ParseKmlCoordinates(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(tuple =>
            {
                var parts = tuple.Split(',');
                return (
                    double.Parse(parts[0], CultureInfo.InvariantCulture),
                    double.Parse(parts[1], CultureInfo.InvariantCulture));
            })
            .ToArray();

    private static double SignedArea((double X, double Y)[] ring)
    {
        var twiceArea = 0.0;
        for (var i = 0; i < ring.Length - 1; i++)
        {
            twiceArea += (ring[i].X * ring[i + 1].Y) - (ring[i + 1].X * ring[i].Y);
        }

        return twiceArea / 2.0;
    }
}
