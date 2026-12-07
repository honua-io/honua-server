// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_NonAsciiPropertyKeys_PublishedUnderDerivedNamesWithAWarningEach()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},
               "properties":{"sid":"A1","name":"Honolulu","ʻāina":"mokupuni","名前":"名-A1","länge_straße":"x"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},
               "properties":{"sid":"A2","name":"Hilo","ʻāina":"moku","名前":"名-A2","länge_straße":"y"}}]}
            """;
        var imported = await ImportAsync("unicode_keys", "unicode.geojson", Encoding.UTF8.GetBytes(json));

        imported.Result.TypedColumns.Select(column => column.Name).Should().BeEquivalentTo("sid", "name", "__ina", "__", "l_nge_stra_e");
        foreach (var (key, published) in new[] { ("ʻāina", "__ina"), ("名前", "__"), ("länge_straße", "l_nge_stra_e") })
        {
            imported.Result.Warnings.Should().ContainSingle(warning =>
                warning.Contains($"'{key}' was published as '{published}'", StringComparison.Ordinal));
        }

        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT "__" FROM "{imported.Schema}"."{imported.Table}" ORDER BY id
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("名-A1");
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("名-A2");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CsvHeadersWithSpacesHyphensAndLeadingDigits_PublishEveryColumn()
    {
        var imported = await ImportAsync("csv_odd_headers", "odd.csv",
            Encoding.UTF8.GetBytes("Site Address,Zip-Code,2020_POP,lon,lat\n1 Main St,96813,350000,-157.8,21.3\n"));

        imported.Result.TypedColumns.Select(column => column.Name).Should().Contain(["site_address", "zip_code", "_2020_pop"]);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""SELECT site_address || '|' || zip_code::text || '|' || _2020_pop::text FROM "{imported.Schema}"."{imported.Table}" """;
        (await command.ExecuteScalarAsync()).Should().Be("1 Main St|96813|350000");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_TwoHundredColumns_PublishesEveryColumn()
    {
        var headers = string.Join(",", Enumerable.Range(0, 200).Select(index => $"field_{index}"));
        var values = string.Join(",", Enumerable.Repeat("1", 200));

        var imported = await ImportAsync("csv_wide", "wide.csv", Encoding.UTF8.GetBytes($"{headers},lon,lat\n{values},-157,21"));

        imported.Result.TypedColumns.Should().HaveCount(200);
    }
}
