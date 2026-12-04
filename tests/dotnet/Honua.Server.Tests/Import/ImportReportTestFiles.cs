// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Npgsql;

namespace Honua.Server.Tests.Import;

// Source files with a known mix of rows: valid squares are stored, a self-intersecting bow tie is
// repaired, and a polygon whose four vertices are one point is rejected because repair leaves nothing.
internal static class ImportReportTestFiles
{
    public const string BowTie = "POLYGON((0 0,1 1,1 0,0 1,0 0))";
    public static readonly int[] RejectedRows = [3, 5];
    public const int RepairedRow = 2;

    public static string Square(int offset) => FormattableString.Invariant(
        $"POLYGON(({offset} {offset},{offset + 1} {offset},{offset + 1} {offset + 1},{offset} {offset + 1},{offset} {offset}))");

    public static string Collapsed(int offset) => FormattableString.Invariant(
        $"POLYGON(({offset} {offset},{offset} {offset},{offset} {offset},{offset} {offset}))");

    public static string Csv() => string.Join('\n',
        "name,wkt",
        $"alpha,\"{Square(10)}\"",
        $"bravo,\"{BowTie}\"",
        $"charlie,\"{Collapsed(20)}\"",
        $"delta,\"{Square(30)}\"",
        $"echo,\"{Collapsed(40)}\"") + "\n";

    public static string GeoJson() => $$"""
        {"type":"FeatureCollection","features":[
          {{Feature("a", "alpha", "[[[10,10],[11,10],[11,11],[10,11],[10,10]]]")}},
          {{Feature("b", "bravo", "[[[0,0],[1,1],[1,0],[0,1],[0,0]]]")}},
          {{Feature("c", "charlie", "[[[20,20],[20,20],[20,20],[20,20]]]")}},
          {{Feature("d", "delta", "[[[30,30],[31,30],[31,31],[30,31],[30,30]]]")}},
          {{Feature("e", "echo", "[[[40,40],[40,40],[40,40],[40,40]]]")}}
        ]}
        """;

    private static string Feature(string id, string name, string rings)
        => $$$"""{"type":"Feature","id":"{{{id}}}","geometry":{"type":"Polygon","coordinates":{{{rings}}}},"properties":{"name":"{{{name}}}"}}""";

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    public static Task<IReadOnlyList<string>> StoredNamesAsync(WebAppFixture fixture, string physicalTable)
        => StoredValuesAsync(fixture, physicalTable, "name");

    public static async Task<IReadOnlyList<string>> StoredValuesAsync(WebAppFixture fixture, string physicalTable, string column)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT properties->>@column FROM honua_data.\"{physicalTable}\" ORDER BY properties->>'name'", connection);
        command.Parameters.AddWithValue("column", column);
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    public static async Task DropAsync(WebAppFixture fixture, string physicalTable)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync();
        await using var drop = new NpgsqlCommand($"DROP TABLE IF EXISTS honua_data.\"{physicalTable}\"", connection);
        await drop.ExecuteNonQueryAsync();
    }
}

internal sealed record ImportReportUpload(string FileName, string Body, string Table)
{
    public bool Background { get; init; }

    public int? SourceSrid { get; init; } = 4326;
}
