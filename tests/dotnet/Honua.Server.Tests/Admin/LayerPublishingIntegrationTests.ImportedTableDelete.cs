// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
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

    private const string MixedGeometrySource = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"name":"Alpha"}},
          {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},"properties":{"name":"Bravo"}}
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
    [Operation(Operations.Import)]
    [Operation(Operations.Create)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_MixedGeometryPublishedAsPointThenServiceDeleted_DropsTableAndItsFamilyView()
    {
        var (imported, familyView) = await PublishMixedTablePointsThenDeleteServiceAsync();

        using var response = await DeleteConnectionTableAsync(imported.Schema, imported.PhysicalTableName);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await TableExistsAsync(imported.Schema, imported.PhysicalTableName)).Should().BeFalse();
        (await TableExistsAsync(imported.Schema, familyView)).Should().BeFalse();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Import)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_ViewOutsideHonua_RefusedNamingTheView()
    {
        var imported = await ImportIntoSecureConnectionAsync(TwoPointSource, "viewed.geojson");
        var view = $"report_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"CREATE VIEW \"{imported.Schema}\".\"{view}\" AS SELECT * FROM \"{imported.Schema}\".\"{imported.PhysicalTableName}\";");
        try
        {
            using var response = await DeleteConnectionTableAsync(imported.Schema, imported.PhysicalTableName);

            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
            using var body = JsonDocument.Parse(payload);
            body.RootElement.GetProperty("message").GetString().Should().Contain(view);
            body.RootElement.GetProperty("data").GetProperty("dependentObjects").EnumerateArray()
                .Select(static name => name.GetString()).Should().ContainSingle().Which.Should().EndWith(view);
            (await TableExistsAsync(imported.Schema, imported.PhysicalTableName)).Should().BeTrue();
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP VIEW IF EXISTS \"{imported.Schema}\".\"{view}\";");
        }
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

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_ViewOverItsFamilyView_RefusedNamingTheViewAndKeepsBoth()
    {
        var (imported, familyView) = await PublishMixedTablePointsThenDeleteServiceAsync();
        var view = $"report_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"CREATE VIEW \"{imported.Schema}\".\"{view}\" AS SELECT * FROM \"{imported.Schema}\".\"{familyView}\";");
        try
        {
            using var response = await DeleteConnectionTableAsync(imported.Schema, imported.PhysicalTableName);

            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
            using var body = JsonDocument.Parse(payload);
            body.RootElement.GetProperty("data").GetProperty("dependentObjects").EnumerateArray()
                .Select(static name => name.GetString()).Should().ContainSingle().Which.Should().EndWith(view);
            (await TableExistsAsync(imported.Schema, imported.PhysicalTableName)).Should().BeTrue();
            (await TableExistsAsync(imported.Schema, familyView)).Should().BeTrue();
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP VIEW IF EXISTS \"{imported.Schema}\".\"{view}\";");
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Import)]
    [Operation(Operations.Create)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_MixedTableReferencedByManagedLayerFamilyView_RefusedAndKeepsBoth()
    {
        var imported = await ImportIntoSecureConnectionAsync(MixedGeometrySource, "mixed-managed.geojson");
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = imported.Schema,
            Table = imported.PhysicalTableName,
            LayerName = "Mixed managed polygons",
            GeometryColumn = "geometry",
            GeometryType = "Polygon",
            PrimaryKey = "id",
            Fields = ["id", "name"],
            ServiceName = _serviceName,
            CreateEditableCopy = true,
            Enabled = true
        });
        _layerId = layer.StorageLayerId;
        var familyView = $"{imported.PhysicalTableName}__honua_pg";
        (await TableExistsAsync(imported.Schema, familyView)).Should().BeTrue();

        using var response = await DeleteConnectionTableAsync(imported.Schema, imported.PhysicalTableName);

        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
        using var body = JsonDocument.Parse(payload);
        body.RootElement.GetProperty("data").GetProperty("outcome").GetString().Should().Be("InUse");
        (await TableExistsAsync(imported.Schema, imported.PhysicalTableName)).Should().BeTrue();
        (await TableExistsAsync(imported.Schema, familyView)).Should().BeTrue();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Import)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DeleteImportedTable_ExternalLayerSharingSameSchemaAndTableName_DropsLocalTable()
    {
        var imported = await ImportIntoSecureConnectionAsync(TwoPointSource, "local-unused.geojson");
        int? externalLayerId = null;
        try
        {
            externalLayerId = await InsertExternalLayerReferenceAsync(imported.Schema, imported.PhysicalTableName);

            using var response = await DeleteConnectionTableAsync(imported.Schema, imported.PhysicalTableName);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            (await TableExistsAsync(imported.Schema, imported.PhysicalTableName)).Should().BeFalse();
        }
        finally
        {
            if (externalLayerId.HasValue)
            {
                await DeleteLayerReferenceAsync(externalLayerId.Value);
            }
        }
    }

    private async Task<int> InsertExternalLayerReferenceAsync(string schema, string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var insert = new NpgsqlCommand("""
            INSERT INTO honua.layers (
                layer_name, table_schema, table_name, primary_key_column,
                geometry_column, geometry_type, srid, storage_srid, enabled, source_connection_id)
            VALUES (
                'Remote Same Name', @schema, @table, 'id',
                'geometry', 'Point', 4326, 4326, true, @sourceConnectionId)
            RETURNING layer_id;
            """, connection);
        insert.Parameters.AddWithValue("schema", schema);
        insert.Parameters.AddWithValue("table", table);
        insert.Parameters.AddWithValue("sourceConnectionId", Guid.NewGuid());
        return Convert.ToInt32(await insert.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task DeleteLayerReferenceAsync(int layerId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var delete = new NpgsqlCommand("DELETE FROM honua.layers WHERE layer_id = @layerId", connection);
        delete.Parameters.AddWithValue("layerId", layerId);
        await delete.ExecuteNonQueryAsync();
    }

    private async Task<(ImportedForPublishing Imported, string FamilyView)> PublishMixedTablePointsThenDeleteServiceAsync()
    {
        var imported = await ImportIntoSecureConnectionAsync(MixedGeometrySource, "mixed.geojson");
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = imported.Schema,
            Table = imported.PhysicalTableName,
            LayerName = "Mixed points",
            GeometryColumn = "geometry",
            GeometryType = "Point",
            PrimaryKey = "id",
            Fields = ["id", "name"],
            ServiceName = _serviceName,
            Enabled = true
        });
        _layerId = layer.StorageLayerId;
        var familyView = $"{imported.PhysicalTableName}__honua_pt";
        (await TableExistsAsync(imported.Schema, familyView)).Should().BeTrue("publishing one geometry type of a mixed table reads a view");

        using var deleteService = await _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
        deleteService.StatusCode.Should().Be(HttpStatusCode.OK, await deleteService.Content.ReadAsStringAsync());
        return (imported, familyView);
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
