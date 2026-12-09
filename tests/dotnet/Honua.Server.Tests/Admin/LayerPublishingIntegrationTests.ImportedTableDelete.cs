// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string TwoPointSource = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"name":"Alpha"}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"name":"Bravo"}}
        ]}
        """;

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Import)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_NeverPublished_DropsTheTable()
    {
        var imported = await ImportIntoSecureConnectionAsync(TwoPointSource, "unpublished.geojson");

        using var response = await DeleteConnectionTableAsync(imported.Schema, imported.PhysicalTableName);

        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var body = JsonDocument.Parse(payload);
        body.RootElement.GetProperty("data").GetProperty("outcome").GetString().Should().Be("Deleted");
        (await TableExistsAsync(imported.Schema, imported.PhysicalTableName)).Should().BeFalse();
        using var again = await DeleteConnectionTableAsync(imported.Schema, imported.PhysicalTableName);
        again.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Import)]
    [Operation(Operations.Create)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_PublishedAsLayer_RefusedNamingTheLayer()
    {
        await ImportAndPublishAttributesAsync(TwoPointSource, ["id", "name"]);

        using var response = await DeleteConnectionTableAsync(_importedTableSchema!, _importedTableName!);

        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
        using var body = JsonDocument.Parse(payload);
        body.RootElement.GetProperty("message").GetString().Should().Contain("Imported attributes");
        var data = body.RootElement.GetProperty("data");
        data.GetProperty("outcome").GetString().Should().Be("InUse");
        data.GetProperty("references").EnumerateArray().Select(reference => reference.GetProperty("layerName").GetString())
            .Should().Equal("Imported attributes");
        (await TableExistsAsync(_importedTableSchema!, _importedTableName!)).Should().BeTrue();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_TableNoImportCreated_RefusedAndKept()
    {
        using var response = await DeleteConnectionTableAsync(_schema, _tableName);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await TableExistsAsync(_schema, _tableName)).Should().BeTrue();
    }

    private Task<HttpResponseMessage> DeleteConnectionTableAsync(string schema, string table)
        => _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/tables/{Uri.EscapeDataString(schema)}/{Uri.EscapeDataString(table)}");

    private async Task<bool> TableExistsAsync(string schema, string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass(format('%I.%I', @schema, @table)) IS NOT NULL", connection);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return await command.ExecuteScalarAsync() is true;
    }
}
