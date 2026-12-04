// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const double WebMercatorHalfWorld = 20037508.342789244;

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ToWebMercator_FitsPolarWorldAndAntimeridianPolygonsAndWarns()
    {
        var geoJson = FeatureCollection(
            ("south_pole_cap", "[[-180,-90],[180,-90],[180,-60],[-180,-60],[-180,-90]]"),
            ("whole_world", "[[-180,-90],[180,-90],[180,90],[-180,90],[-180,-90]]"),
            ("antimeridian", "[[170,-20],[190,-20],[190,-10],[170,-10],[170,-20]]"),
            ("near_pole_only", "[[10,86],[20,86],[20,89],[10,89],[10,86]]"),
            ("honolulu", "[[-157.9,21.3],[-157.8,21.3],[-157.8,21.4],[-157.9,21.4],[-157.9,21.3]]"));

        var imported = await ImportAsync(new ImportSource("to_web_mercator", "world.geojson", Encoding.UTF8.GetBytes(geoJson)), 3857);

        imported.Result.FeatureCount.Should().Be(4);
        imported.Result.Warnings.Should().Contain(warning => warning.Contains("Web Mercator", StringComparison.Ordinal));
        var stored = await StoredExtentsAsync(imported);
        stored.Values.Should().OnlyContain(extent => Math.Abs(extent.MaxAbsOrdinate) <= WebMercatorHalfWorld + 1);
        stored["antimeridian"].Parts.Should().Be(2);
        stored["antimeridian"].Area.Should().BeInRange(2.5e12, 2.6e12);
        stored.Should().NotContainKey("near_pole_only");
    }

    private static string FeatureCollection(params (string Name, string Ring)[] polygons)
        => "{\"type\":\"FeatureCollection\",\"features\":["
            + string.Join(",", polygons.Select(polygon =>
                $"{{\"type\":\"Feature\",\"properties\":{{\"name\":\"{polygon.Name}\"}},"
                + $"\"geometry\":{{\"type\":\"Polygon\",\"coordinates\":[{polygon.Ring}]}}}}"))
            + "]}";

    private async Task<Dictionary<string, StoredExtent>> StoredExtentsAsync(ImportedTable imported)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT name, ST_NumGeometries(geometry), ST_Area(geometry),
                   GREATEST(ABS(ST_XMin(geometry)), ABS(ST_XMax(geometry)), ABS(ST_YMin(geometry)), ABS(ST_YMax(geometry)))
            FROM "{imported.Schema}"."{imported.Table}"
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var extents = new Dictionary<string, StoredExtent>();
        while (await reader.ReadAsync())
        {
            extents[reader.GetString(0)] = new StoredExtent(
                reader.GetInt32(1),
                Convert.ToDouble(reader.GetValue(2), CultureInfo.InvariantCulture),
                Convert.ToDouble(reader.GetValue(3), CultureInfo.InvariantCulture));
        }

        return extents;
    }

    private sealed record StoredExtent(int Parts, double Area, double MaxAbsOrdinate);
}
