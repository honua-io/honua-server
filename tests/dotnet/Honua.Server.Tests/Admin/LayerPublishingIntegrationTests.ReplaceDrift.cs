// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string ParcelsAtPublish = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"name":"base-1","lien":null,"acres":1.5,"floors":1}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.7,21.4]},"properties":{"name":"base-2","lien":null,"acres":2.25,"floors":2}}]}
        """;

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ReplaceImport_ColumnNewInReplacementFile_IsPublishedOnBoundLayer()
    {
        var tableName = await ImportAndPublishAttributesAsync(TwoNamedPoints, ["id", "name", "pop"]);
        var withZone = TwoNamedPoints.Replace("\"pop\":2}", "\"pop\":2,\"zone\":\"R-5\"}", StringComparison.Ordinal);

        var replaced = await UploadImportAsync(new ImportUpload(tableName, withZone, "next.geojson") { Replace = true });

        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        (await PublishedFieldTypesAsync()).Should().ContainKey("zone");
        using var zoned = JsonDocument.Parse(await ReadFeatureServerAsync("zone = 'R-5'", "id ASC"));
        zoned.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("attributes").GetProperty("name").GetString().Should().Be("base-2");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ReplaceImport_ColumnStillWaitingToBecomeAField_IsPublishedByTheNextReplacement()
    {
        var tableName = await ImportAndPublishAttributesAsync(TwoNamedPoints, ["id", "name", "pop"]);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE "{_importedTableSchema}"."{_importedTableName}" ADD COLUMN zone text;
            COMMENT ON COLUMN "{_importedTableSchema}"."{_importedTableName}".zone IS '{ImportAddedColumns.Marker}';
            """);
        var withZone = TwoNamedPoints.Replace("\"pop\":2}", "\"pop\":2,\"zone\":\"R-5\"}", StringComparison.Ordinal);

        var replaced = await UploadImportAsync(new ImportUpload(tableName, withZone, "next.geojson") { Replace = true });

        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        (await PublishedFieldTypesAsync()).Should().ContainKey("zone");
        using var zoned = JsonDocument.Parse(await ReadFeatureServerAsync("zone = 'R-5'", "id ASC"));
        zoned.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task ReplaceImport_OrdinaryTypeDriftUnderPublishedFields_KeepsOrWidensThePublishedTypes()
    {
        var tableName = await ImportAndPublishAttributesAsync(ParcelsAtPublish, ["id", "name", "lien", "acres", "floors"]);
        var published = await PublishedFieldTypesAsync();
        const string drifted = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"name":"base-1","lien":1200,"acres":3,"floors":1.5}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.7,21.4]},"properties":{"name":"base-2","lien":null,"acres":4,"floors":2}}]}
            """;

        var replaced = await UploadImportAsync(new ImportUpload(tableName, drifted, "next.geojson") { Replace = true });

        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        var types = await PublishedFieldTypesAsync();
        types["lien"].Should().Be(published["lien"]);
        types["acres"].Should().Be(published["acres"]).And.Be("esriFieldTypeDouble");
        types["floors"].Should().Be("esriFieldTypeDouble");
        using var rows = JsonDocument.Parse(await ReadFeatureServerAsync("floors = 1.5", "id ASC"));
        rows.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("attributes").GetProperty("lien").GetString().Should().Be("1200");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task ReplaceImport_TextUnderPublishedNumberField_IsRefused()
    {
        var tableName = await ImportAndPublishAttributesAsync(ParcelsAtPublish, ["id", "name", "acres"]);
        var withText = ParcelsAtPublish.Replace("\"acres\":1.5", "\"acres\":\"big\"", StringComparison.Ordinal)
            .Replace("\"acres\":2.25", "\"acres\":\"small\"", StringComparison.Ordinal);

        var refused = await UploadRefusedImportAsync(new ImportUpload(tableName, withText, "next.geojson") { Replace = true });

        refused.Detail.Should().Contain("field 'acres' changes from");
    }
}
