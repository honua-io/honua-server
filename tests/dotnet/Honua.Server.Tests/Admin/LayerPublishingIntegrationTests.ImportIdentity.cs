// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Import;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.Mcp)]
    [Operation(Operations.Import)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    public async Task PublishImportedSourceObjectId_RestAndMcpPreserveBusinessIdentity()
    {
        const string source = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"objectid":1899,"name":"Alpha"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-155.1,19.7]},"properties":{"objectid":2848,"name":"Bravo"}}
            ]}
            """;
        await ImportAndPublishAttributesAsync(source, ["id", "objectid", "name", "properties"]);
        using var rest = JsonDocument.Parse(await ReadFeatureServerAsync("objectid=1899", "id ASC"));
        var feature = rest.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
        feature.GetProperty("attributes").GetProperty("objectid").GetInt64().Should().Be(1899);
        feature.GetProperty("attributes").GetProperty("id").GetInt64().Should().Be(1);
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().BeApproximately(-157.8, 0.000001);
        using var canonical = JsonDocument.Parse(await ReadFeatureServerAsync("id=1", "id ASC"));
        canonical.RootElement.GetProperty("features")[0].GetProperty("attributes").GetProperty("objectid").GetInt64().Should().Be(1899);
        var catalogLayer = await ReadImportedGeometryCatalogLayerAsync();
        var mcp = await CallGeometryCatalogAsync("honua_query_features", new
        {
            serviceId = catalogLayer.GetProperty("serviceId").GetString(),
            serviceLayerIndex = catalogLayer.GetProperty("serviceLayerIndex").GetInt32(),
            where = "objectid=1899",
            outFields = new[] { "id", "objectid", "name" },
            limit = 10
        });
        var attributes = mcp.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject.GetProperty("attributes");
        attributes.GetProperty("objectid").GetInt64().Should().Be(1899);
        attributes.GetProperty("name").GetString().Should().Be("Alpha");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Import)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /api/v1/admin/connections/{id}/tables/validate")]
    public async Task PublishImportedCsv_DefaultFields_ExposesSourceIdWithoutInternalColumns()
    {
        const string source = "id,name,lon,lat\n001,a,-157,21\n1,b,-156,21";
        await ImportAndPublishAttributesAsync(source, [], "attributes.csv");
        await AssertImportedBookkeepingSelectionAsync();
        using var rest = JsonDocument.Parse(await ReadFeatureServerAsync("source_id='001'", "id ASC"));
        var attributes = rest.RootElement.GetProperty("features").EnumerateArray()
            .Should().ContainSingle().Subject.GetProperty("attributes");
        attributes.GetProperty("source_id").GetString().Should().Be("001");
        attributes.GetProperty("name").GetString().Should().Be("a");
        attributes.TryGetProperty("properties", out _).Should().BeFalse();
        attributes.TryGetProperty("created_at", out _).Should().BeFalse();

        using var ogc = JsonDocument.Parse(await ReadOgcItemsAsync(
            $"filter={Uri.EscapeDataString("source_id = '001'")}"));
        var properties = ogc.RootElement.GetProperty("features").EnumerateArray()
            .Should().ContainSingle().Subject.GetProperty("properties");
        properties.GetProperty("source_id").GetString().Should().Be("001");
        properties.GetProperty("name").GetString().Should().Be("a");
        properties.TryGetProperty("properties", out _).Should().BeFalse();
        properties.TryGetProperty("created_at", out _).Should().BeFalse();
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("honua:import-owned:v1")]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PublishOrdinaryTable_DefaultFields_PreservesUserPropertiesAndCreatedAt(string? ownershipMarker)
    {
        var tableName = $"user_attributes_{Guid.NewGuid():N}";
        _legacyImportedTableName = tableName;
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($$"""
            CREATE TABLE public.{{tableName}} (
                id integer PRIMARY KEY,
                geometry geometry(Point,4326),
                properties jsonb,
                created_at timestamptz);
            INSERT INTO public.{{tableName}} VALUES (
                1, ST_SetSRID(ST_MakePoint(-157,21),4326),
                '{"business":"value"}'::jsonb, '2026-01-01T00:00:00Z');
            """);
        if (ownershipMarker is not null)
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"COMMENT ON TABLE public.{tableName} IS '{ownershipMarker}'");
        }
        var published = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = "public",
            Table = tableName,
            LayerName = "User attributes",
            PrimaryKey = "id",
            Fields = [],
            ServiceName = _serviceName,
            Enabled = true
        });
        TrackPublishedLayer(published);
        using var rest = JsonDocument.Parse(await ReadFeatureServerAsync("id=1", "id ASC"));
        var attributes = rest.RootElement.GetProperty("features").EnumerateArray()
            .Should().ContainSingle().Subject.GetProperty("attributes");
        using var userProperties = JsonDocument.Parse(attributes.GetProperty("properties").GetString()!);
        userProperties.RootElement.GetProperty("business").GetString().Should().Be("value");
        attributes.TryGetProperty("created_at", out _).Should().BeTrue();
    }

    private async Task AssertImportedBookkeepingSelectionAsync()
    {
        var validation = await ValidateTableForPublishAsync(new ValidateTablePublishRequest
        {
            Schema = _importedTableSchema!,
            Table = _importedTableName!,
            PrimaryKey = "id",
            Fields = []
        });
        validation.Fields.Where(field => field.IsSelected).Select(field => field.Name)
            .Should().Contain("source_id").And.NotContain(["properties", "created_at"]);
        var explicitValidation = await ValidateTableForPublishAsync(new ValidateTablePublishRequest
        {
            Schema = _importedTableSchema!,
            Table = _importedTableName!,
            PrimaryKey = "id",
            Fields = ["id", "properties", "created_at"]
        });
        explicitValidation.Fields.Where(field => field.IsSelected).Select(field => field.Name)
            .Should().BeEquivalentTo("id", "properties", "created_at");
    }

    private async Task<string> ImportAndPublishAttributesAsync(string source, string[] fields, string fileName = "attributes.geojson")
    {
        var imported = await ImportIntoSecureConnectionAsync(source, fileName);
        imported.Result.FeatureCount.Should().Be(2);
        var published = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = imported.Schema,
            Table = imported.PhysicalTableName,
            LayerName = "Imported attributes",
            PrimaryKey = "id",
            Fields = fields,
            ServiceName = _serviceName,
            Enabled = true
        });
        TrackPublishedLayer(published);
        return imported.TableName;
    }

    private async Task<ImportedForPublishing> ImportIntoSecureConnectionAsync(string source, string fileName)
    {
        await InstallImportFunctionsAsync();
        await DeleteSecureConnectionAsync();
        _connectionCreated = false;
        var connection = new NpgsqlConnectionStringBuilder(_fixture.Postgres.ConnectionString)
        {
            SearchPath = $"{_fixture.CurrentSchema},public"
        };
        await CreateSecureConnectionAsync(connection.ConnectionString);
        var tableName = $"attributes_{Guid.NewGuid():N}";
        var imported = await UploadImportAsync(tableName, source, fileName);
        imported.Success.Should().BeTrue(imported.ErrorMessage);
        _importedTableSchema = imported.Schema;
        _importedTableName = imported.PhysicalTableName;
        return new ImportedForPublishing(tableName, imported);
    }

    private sealed record ImportedForPublishing(string TableName, ImportResult Result)
    {
        public string Schema => Result.Schema!;

        public string PhysicalTableName => Result.PhysicalTableName!;
    }

    private sealed record ImportUpload(string TableName, string Source, string FileName)
    {
        public string TargetSrid { get; init; } = "4326";

        public bool Replace { get; init; }
    }

    private Task<ImportResult> UploadImportAsync(string tableName, string source, string fileName)
        => UploadImportAsync(new ImportUpload(tableName, source, fileName));

    private async Task<ImportResult> UploadImportAsync(ImportUpload request)
    {
        using var upload = ImportForm(request);
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", upload);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        return JsonSerializer.Deserialize<ImportResult>(payload, _jsonOptions)!;
    }

    private async Task<ImportFailureBody> UploadRefusedImportAsync(ImportUpload request)
    {
        using var upload = ImportForm(request);
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", upload);
        return await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
    }

    private static MultipartFormDataContent ImportForm(ImportUpload request)
        => UploadRequestTestHost.Form(
            request.FileName,
            request.Source,
            ("TableName", request.TableName),
            ("TargetSrid", request.TargetSrid),
            ("SourceSrid", "4326"),
            ("OverwriteExisting", request.Replace ? "true" : "false"));
}
