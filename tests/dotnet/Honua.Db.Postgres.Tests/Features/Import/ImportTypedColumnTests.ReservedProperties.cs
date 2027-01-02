// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTheory]
    [InlineData("id", "src-101")]
    [InlineData("geometry", "text-geom-a")]
    [InlineData("ID", "src-101")]
    [InlineData("Geometry", "text-geom-a")]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReservedSourceProperty_ReportsHiddenValueAndKeepsOriginal(
        string name, string value)
    {
        var json = $$$"""
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},
               "properties":{"{{{name}}}":"{{{value}}}","name":"row0"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},
               "properties":{"{{{name}}}":"{{{value}}}","name":"row1"}}]}
            """;
        var imported = await ImportAsync("reserved_source", "reserved.geojson", Encoding.UTF8.GetBytes(json));

        imported.Result.Warnings.Should().ContainSingle(warning => name.Equals("id", StringComparison.OrdinalIgnoreCase)
            ? warning == "The source 'id' property is available as 'source_id'; 'id' is the generated feature key."
            : warning.Contains($"'{name}'", StringComparison.Ordinal) && warning.Contains("source_geometry", StringComparison.Ordinal));
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, ST_AsText(geometry), properties->>@name
            FROM "{imported.Schema}"."{imported.Table}" ORDER BY id
            """;
        command.Parameters.AddWithValue("name", name);
        await using var reader = await command.ExecuteReaderAsync();
        for (var id = 1; id <= 2; id++)
        {
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetInt32(0).Should().Be(id);
            reader.GetString(1).Should().Be(id == 1 ? "POINT(1 2)" : "POINT(3 4)");
            reader.GetString(2).Should().Be(value);
        }
        (await reader.ReadAsync()).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeoJsonTopLevelIdAndPropertyId_KeepsBothAndReportsTheRename()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","id":"A-1","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"id":7,"name":"row0"}}]}
            """;
        var imported = await ImportAsync("both_ids", "both-ids.geojson", Encoding.UTF8.GetBytes(json));

        imported.Result.Warnings.Should().Contain(
            "Some features carry both a top-level 'id' and a 'properties.id'; the top-level id is in 'source_id' and the property was kept as 'property_id'.");
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT properties->>'id', properties->>'source_id', properties->>'property_id'
            FROM "{imported.Schema}"."{imported.Table}"
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("A-1");
        reader.GetString(1).Should().Be("A-1");
        reader.GetString(2).Should().Be("7");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_KmlExtendedDataNamedLikeThePlacemarkName_ReportsTheRename()
    {
        const string kml = """
            <kml xmlns="http://www.opengis.net/kml/2.2"><Placemark>
              <name>Station 12</name>
              <ExtendedData><Data name="name"><value>J. Alvarez</value></Data></ExtendedData>
              <Point><coordinates>-157.8,21.3</coordinates></Point>
            </Placemark></kml>
            """;

        var imported = await ImportAsync("kml_names", "names.kml", Encoding.UTF8.GetBytes(kml));

        imported.Result.Warnings.Should().Contain(
            "KML ExtendedData field 'name' has the same name as another field of its placemark and was preserved as 'extended_name'.");
    }
}
