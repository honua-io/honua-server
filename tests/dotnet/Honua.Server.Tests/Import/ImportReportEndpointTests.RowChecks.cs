// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    private const string Inspections = """
        id,name,lon,lat,score,inspected_on
        1,alpha,-157.85,21.30,91,2026-11-02
        2,bravo,-157.86,21.31,88,not a date
        3,charlie,-157.87,21.32,75,2026-11-04
        3,delta,-157.88,21.33,82,2026-11-05
        5,echo,-157.89,,eighty,2026-11-06
        6,foxtrot,-999,95,90,2026-11-07

        """;

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rows")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rejected-rows")]
    public async Task ImportFile_InspectionRows_RejectsImpossibleCoordinatesAndMistypedValuesAndFlagsRepeatedIds()
    {
        var report = await RunImportAsync(new ImportReportUpload("inspections.csv", Inspections, NewTable()));

        report.GetProperty("outcome").GetString().Should().Be("succeeded-with-issues", report.ToString());
        (report.GetProperty("rowsRead").GetInt32(), report.GetProperty("rowsStored").GetInt32(), report.GetProperty("rowsRejected").GetInt32())
            .Should().Be((6, 3, 3), report.ToString());
        report.GetProperty("categories").GetProperty("type-mismatch").GetInt32().Should().Be(2);
        report.GetProperty("categories").GetProperty("coordinate-out-of-range").GetInt32().Should().Be(1);
        var warnings = report.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString()!).ToArray();
        warnings.Should().Contain(warning => warning.Contains("'3' (rows 3 and 4)", StringComparison.Ordinal)
            && warning.Contains("'source_id' holds the repeated values", StringComparison.Ordinal));
        warnings.Should().Contain("The CSV 'id' column is available as 'source_id'; 'id' is the generated feature key.");

        var rows = (await GetJsonAsync($"{report.GetProperty("url").GetString()}/rows")).GetProperty("rows").EnumerateArray()
            .Select(static row => (Row: row.GetProperty("sourceRow").GetInt32(), Action: row.GetProperty("action").GetString(),
                Category: row.GetProperty("category").GetString(), Field: FieldOf(row),
                Reason: row.GetProperty("reason").GetString()!))
            .ToArray();
        rows.Select(static row => (row.Row, row.Action, row.Category, row.Field)).Should().Equal(
            (2, "rejected", "type-mismatch", "inspected_on"),
            (5, "rejected", "type-mismatch", "score"),
            (6, "rejected", "coordinate-out-of-range", null));
        rows[0].Reason.Should().Contain("'not a date'").And.Contain("dates");
        rows[1].Reason.Should().Contain("'eighty'").And.Contain("numbers");
        rows[2].Reason.Should().Contain("Longitude -999").And.Contain("EPSG:4326");

        var physical = report.GetProperty("dataset").GetProperty("physicalTable").GetString()!;
        (await ImportReportTestFiles.StoredNamesAsync(_fixture, physical)).Should().Equal("alpha", "charlie", "delta");
        (await ImportReportTestFiles.StoredValuesAsync(_fixture, physical, "source_id")).Should().Equal("1", "3", "3");
        (await ColumnTypesAsync(physical)).Should().Contain(("score", "bigint")).And.Contain(("inspected_on", "date"));

        using var download = await _admin.GetAsync(report.GetProperty("rejectedRowsUrl").GetString());
        var downloaded = await download.Content.ReadAsStringAsync();
        download.StatusCode.Should().Be(HttpStatusCode.OK, downloaded);
        ImportReportRoundTrip.ReadCsv(downloaded).Select(static row => (row.Name, row.SourceRow))
            .Should().Equal(("bravo", 2), ("echo", 5), ("foxtrot", 6));
        ImportReportRoundTrip.ReadCsvColumn(downloaded, "score").Should().Equal("88", "eighty", "90");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task ImportFile_GeoJsonFeatureIds_PublishedAsSourceId()
    {
        const string parks = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","id":"park-1","geometry":{"type":"Point","coordinates":[-157.82,21.27]},"properties":{"name":"alpha"}},
              {"type":"Feature","id":"park-2","geometry":{"type":"Point","coordinates":[-157.83,21.28]},"properties":{"name":"bravo"}},
              {"type":"Feature","id":"park-3","geometry":{"type":"Point","coordinates":[-157.84,21.29]},"properties":{"name":"charlie"}}
            ]}
            """;

        var report = await RunImportAsync(new ImportReportUpload("parks.geojson", parks, NewTable()));

        report.GetProperty("rowsStored").GetInt32().Should().Be(3, report.ToString());
        var warnings = report.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString()!).ToArray();
        warnings.Should().Contain("The source 'id' property is available as 'source_id'; 'id' is the generated feature key.");
        warnings.Should().NotContain(warning => warning.Contains("re-import", StringComparison.Ordinal));
        var physical = report.GetProperty("dataset").GetProperty("physicalTable").GetString()!;
        (await ImportReportTestFiles.StoredValuesAsync(_fixture, physical, "source_id")).Should().Equal("park-1", "park-2", "park-3");
        (await ColumnTypesAsync(physical)).Should().Contain(("source_id", "text"));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task ImportFile_LaterFeatureWithItsOwnSourceId_KeepsSourceIdsInTheAlias()
    {
        const string features = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","id":"a","geometry":{"type":"Point","coordinates":[-157.82,21.27]},"properties":{"name":"alpha"}},
              {"type":"Feature","id":"b","geometry":{"type":"Point","coordinates":[-157.83,21.28]},"properties":{"name":"bravo","source_id":"external"}},
              {"type":"Feature","id":"c","geometry":{"type":"Point","coordinates":[-157.84,21.29]},"properties":{"name":"charlie","source_id":"local","source_source_id":"original"}}
            ]}
            """;

        var report = await RunImportAsync(new ImportReportUpload("mixed-ids.geojson", features, NewTable()));

        report.GetProperty("rowsStored").GetInt32().Should().Be(3, report.ToString());
        var physical = report.GetProperty("dataset").GetProperty("physicalTable").GetString()!;
        (await ImportReportTestFiles.StoredValuesAsync(_fixture, physical, "source_id")).Should().Equal("a", "b", "c");
        (await PropertyAsync(physical, "bravo", "source_source_id")).Should().Be("external");
        (await PropertyAsync(physical, "charlie", "source_source_id")).Should().Be("original");
        (await PropertyAsync(physical, "charlie", "source_source_id_2")).Should().Be("local");
        report.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString())
            .Should().Contain(warning => warning!.Contains("kept as 'source_source_id'", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task ImportFile_SourceIdPropertyBeforeTheFirstFeatureId_AliasAvoidsIt()
    {
        const string features = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.82,21.27]},"properties":{"name":"alpha","source_id":"own"}},
              {"type":"Feature","id":"b","geometry":{"type":"Point","coordinates":[-157.83,21.28]},"properties":{"name":"bravo"}}
            ]}
            """;

        var report = await RunImportAsync(new ImportReportUpload("late-id.geojson", features, NewTable()));

        var physical = report.GetProperty("dataset").GetProperty("physicalTable").GetString()!;
        (await PropertyAsync(physical, "alpha", "source_id")).Should().Be("own");
        (await PropertyAsync(physical, "alpha", "source_id_2")).Should().BeNull();
        (await PropertyAsync(physical, "bravo", "source_id_2")).Should().Be("b");
    }

    private async Task<string?> PropertyAsync(string physicalTable, string name, string property)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT properties->>@property FROM honua_data.\"{physicalTable}\" WHERE properties->>'name' = @name", connection);
        command.Parameters.AddWithValue("property", property);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync() as string;
    }

    private static string? FieldOf(JsonElement row)
        => row.TryGetProperty("field", out var field) ? field.GetString() : null;

    private async Task<IReadOnlyList<(string Column, string Type)>> ColumnTypesAsync(string physicalTable)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT column_name, data_type FROM information_schema.columns WHERE table_schema = 'honua_data' AND table_name = @table",
            connection);
        command.Parameters.AddWithValue("table", physicalTable);
        var columns = new List<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add((reader.GetString(0), reader.GetString(1)));
        }

        return columns;
    }
}
