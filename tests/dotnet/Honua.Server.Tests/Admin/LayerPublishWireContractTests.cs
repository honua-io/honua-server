// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Infrastructure.Models;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Admin;

public sealed class LayerPublishWireContractTests
{
    [UnitTest]
    public void PublishedLayer_SourceGeneratedJson_LabelsStorageHandle()
    {
        var layer = new PublishedLayerSummary
        {
            StorageLayerId = 741,
            LayerName = "Roads",
            Schema = "public",
            Table = "roads",
            GeometryType = "Point",
            ServiceName = "public-roads",
        };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(layer, LayerPublishingJsonContext.Default.PublishedLayerSummary));

        Assert.Equal(741, document.RootElement.GetProperty("storageLayerId").GetInt32());
        Assert.Equal(741, document.RootElement.GetProperty("layerId").GetInt32());
    }

    [UnitTest]
    public void PublishedLayer_InvalidGeometryCheck_IsSerializedAndDocumented()
    {
        var layer = new PublishedLayerSummary
        {
            StorageLayerId = 741,
            LayerName = "Parcels",
            Schema = "public",
            Table = "parcels",
            GeometryType = "Polygon",
            ServiceName = "parcels",
            InvalidGeometryCheck = new TablePublishValidationCheck
            {
                Code = "invalid-geometries",
                Severity = "warning",
                Message = "1 row(s) have invalid geometry.",
                Expected = "0",
                Actual = "1",
            },
        };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(layer, LayerPublishingJsonContext.Default.PublishedLayerSummary));
        using var spec = LoadSpec();

        Assert.Equal("invalid-geometries", document.RootElement.GetProperty("invalidGeometryCheck").GetProperty("code").GetString());
        var schemas = spec.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.GetProperty("PublishedLayerSummary").GetProperty("properties").TryGetProperty("invalidGeometryCheck", out _));
        Assert.True(schemas.GetProperty("LayerTableValidateRequest").GetProperty("properties").TryGetProperty("storageMode", out _));
    }

    [UnitTest]
    public void ExtentAndFeatureRefresh_SourceGeneratedJson_KeepsTheLayerIdAlias()
    {
        var extent = new LayerExtentRefreshLayerResult { StorageLayerId = 12, LayerName = "Roads" };
        var features = new MaterializedFeatureRefreshResult
        {
            StorageLayerId = 12,
            LayerName = "Roads",
            Schema = "public",
            Table = "roads",
            MaterializedFeatureCount = 4,
        };

        using var extentDocument = JsonDocument.Parse(JsonSerializer.Serialize(
            extent, LayerPublishingJsonContext.Default.LayerExtentRefreshLayerResult));
        using var featureDocument = JsonDocument.Parse(JsonSerializer.Serialize(
            features, LayerPublishingJsonContext.Default.MaterializedFeatureRefreshResult));

        Assert.Equal(12, extentDocument.RootElement.GetProperty("storageLayerId").GetInt32());
        Assert.Equal(12, extentDocument.RootElement.GetProperty("layerId").GetInt32());
        Assert.Equal(12, featureDocument.RootElement.GetProperty("storageLayerId").GetInt32());
        Assert.Equal(12, featureDocument.RootElement.GetProperty("layerId").GetInt32());
    }

    [UnitTest]
    public void PublishedLayer_SourceGeneratedJson_EmitsWgs84Extent()
    {
        var layer = new PublishedLayerSummary
        {
            StorageLayerId = 742,
            LayerName = "Parcels",
            Schema = "public",
            Table = "parcels",
            GeometryType = "Polygon",
            ServiceName = "parcels",
            Extent = new PublishedLayerExtent { MinX = -74.017, MinY = 40.703, MaxX = -73.943, MaxY = 40.812 },
        };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(layer, LayerPublishingJsonContext.Default.PublishedLayerSummary));

        var extent = document.RootElement.GetProperty("extent");
        Assert.Equal(-74.017, extent.GetProperty("minX").GetDouble());
        Assert.Equal(40.703, extent.GetProperty("minY").GetDouble());
        Assert.Equal(-73.943, extent.GetProperty("maxX").GetDouble());
        Assert.Equal(40.812, extent.GetProperty("maxY").GetDouble());
    }

    [UnitTheory]
    [InlineData("", true)]
    [InlineData(",\"enabled\":true", true)]
    [InlineData(",\"enabled\":false", false)]
    public void PublishRequest_SourceGeneratedJson_PreservesEnabledDefaultAndExplicitValues(
        string enabledProperty, bool expectedEnabled)
    {
        // Exercise the endpoint's generated contract directly: serializing a CLR request
        // first would emit its initializer and conceal an omitted-property regression.
        var json = "{\"schema\":\"public\",\"table\":\"roads\",\"layerName\":\"Roads\"" + enabledProperty + "}";
        var request = JsonSerializer.Deserialize(json, LayerPublishingJsonContext.Default.PublishLayerRequest);

        Assert.NotNull(request);
        Assert.Equal(expectedEnabled, request.Enabled);
    }

    [UnitTest]
    public void PublishRequest_WithSqlQueryAndOmittedSchemaTable_RoundTripsViaSourceGeneratedJson()
    {
        const string json = """
            {
              "layerName": "CitiesFiltered",
              "primaryKey": "id",
              "sqlQuery": {
                "sql": "SELECT id, name, geom FROM public.cities WHERE population >= :min_pop",
                "parameters": [
                  { "name": "min_pop", "defaultValue": "1000", "validationPattern": "[0-9]+", "dataType": "int" }
                ],
                "statementTimeoutMs": 5000
              }
            }
            """;

        var request = JsonSerializer.Deserialize(json, LayerPublishingJsonContext.Default.PublishLayerRequest);

        Assert.NotNull(request);
        Assert.True(string.IsNullOrEmpty(request.Schema));
        Assert.True(string.IsNullOrEmpty(request.Table));
        Assert.NotNull(request.SqlQuery);
        Assert.Equal(5000, request.SqlQuery.StatementTimeoutMs);
        var parameter = Assert.Single(request.SqlQuery.Parameters);
        Assert.Equal("min_pop", parameter.Name);
        Assert.Equal("1000", parameter.DefaultValue);
        Assert.Equal("[0-9]+", parameter.ValidationPattern);
        Assert.Equal(Honua.Core.Features.Metadata.Domain.V2.SqlQueryParameterType.Int, parameter.DataType);
    }

    [UnitTest]
    public async Task Accepted_EmitsDocumentedHandleAndLocation_WithoutACompletedLayer()
    {
        const string statusUrl = "/api/v1/admin/connections/roads/layers/jobs/publish";
        var result = TypedResults.Accepted(statusUrl,
            ApiResponse<LayerPublishAcceptedResponse>.CreateSuccess(new LayerPublishAcceptedResponse
            {
                JobId = "publish",
                StatusUrl = statusUrl,
                RowsTotal = 330000,
                Status = "Queued",
            }));
        var response = await ExecuteAsync(result);
        using var body = response.Body;
        using var spec = LoadSpec();
        Assert.Equal(202, response.Status);
        Assert.Equal(statusUrl, response.Location);
        var payload = body.RootElement.GetProperty("data");
        Assert.Equal(statusUrl, payload.GetProperty("statusUrl").GetString());
        Assert.Equal(330000, payload.GetProperty("rowsTotal").GetInt64());
        Assert.False(payload.TryGetProperty("storageLayerId", out _));
        var schema = ResponseDataSchema(spec, "/connections/{id}/layers", "post", "202");
        AssertDocumentedProperties(schema, payload);
        Assert.Equal("Queued", Assert.Single(schema.GetProperty("properties").GetProperty("status")
            .GetProperty("enum").EnumerateArray()).GetString());
        Assert.True(spec.RootElement.GetProperty("paths").GetProperty("/connections/{id}/layers")
            .GetProperty("post").GetProperty("responses").GetProperty("202").GetProperty("headers")
            .TryGetProperty("Location", out _));
    }

    [UnitTheory]
    [InlineData("Processing", null, null)]
    [InlineData("Completed", 23, null)]
    [InlineData("Failed", null, "Layer publish failed.")]
    [InlineData("Cancelled", null, null)]
    public async Task Poll_EmitsDocumentedStateAndOptionalResult(string status, int? storageLayerId, string? error)
    {
        var response = await ExecuteAsync(TypedResults.Ok(
            ApiResponse<LayerPublishJobStatusResponse>.CreateSuccess(new LayerPublishJobStatusResponse
            {
                JobId = "publish",
                Status = status,
                RowsMaterialized = storageLayerId.HasValue ? 330000 : 1000,
                RowsTotal = 330000,
                StorageLayerId = storageLayerId,
                ErrorMessage = error,
            })));
        using var body = response.Body;
        using var spec = LoadSpec();
        Assert.Equal(200, response.Status);
        var payload = body.RootElement.GetProperty("data");
        var schema = ResponseDataSchema(spec, "/connections/{id}/layers/jobs/{jobId}", "get", "200");
        AssertDocumentedProperties(schema, payload);
        Assert.Equal(8, schema.GetProperty("properties").EnumerateObject().Count());
        Assert.Contains(status, schema.GetProperty("properties").GetProperty("status").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(status, payload.GetProperty("status").GetString());
        Assert.Equal(storageLayerId.HasValue ? 330000 : 1000, payload.GetProperty("rowsMaterialized").GetInt64());
        Assert.Equal(330000, payload.GetProperty("rowsTotal").GetInt64());
        Assert.True(schema.GetProperty("properties").GetProperty("storageLayerId").GetProperty("nullable").GetBoolean());
        Assert.True(schema.GetProperty("properties").GetProperty("serviceLayerIndex").GetProperty("nullable").GetBoolean());
        Assert.True(schema.GetProperty("properties").GetProperty("errorMessage").GetProperty("nullable").GetBoolean());
        var actualStorageLayerId = payload.GetProperty("storageLayerId");
        Assert.Equal(storageLayerId, actualStorageLayerId.ValueKind == JsonValueKind.Null ? null : actualStorageLayerId.GetInt32());
        var layerIdAlias = payload.GetProperty("layerId");
        Assert.Equal(storageLayerId, layerIdAlias.ValueKind == JsonValueKind.Null ? null : layerIdAlias.GetInt32());
        Assert.True(schema.GetProperty("properties").GetProperty("layerId").GetProperty("deprecated").GetBoolean());
        Assert.Equal(error, payload.GetProperty("errorMessage").GetString());
    }

    [UnitTest]
    public async Task Refusal_EmitsDocumented503ProblemAndMachineReadableRemediation()
    {
        var response = await ExecuteAsync(context => LayerPublishRefusals.ToResult(context));
        using var body = response.Body;
        using var spec = LoadSpec();
        Assert.Equal(503, response.Status);
        var reference = spec.RootElement.GetProperty("paths").GetProperty("/connections/{id}/layers")
            .GetProperty("post").GetProperty("responses").GetProperty("503").GetProperty("content")
            .GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString()!;
        var schema = spec.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty(reference.Split('/')[^1]).GetProperty("allOf")[1];
        foreach (var name in schema.GetProperty("required").EnumerateArray())
        {
            Assert.True(body.RootElement.TryGetProperty(name.GetString()!, out _));
        }
        foreach (var property in schema.GetProperty("properties").EnumerateObject())
        {
            if (property.Value.TryGetProperty("enum", out var values))
            {
                Assert.Equal(Assert.Single(values.EnumerateArray()).GetRawText(),
                    body.RootElement.GetProperty(property.Name).GetRawText());
            }
        }
        Assert.False(body.RootElement.TryGetProperty("jobId", out _));
    }

    private static JsonDocument LoadSpec()
        => JsonDocument.Parse(File.ReadAllText(RepositoryPaths.Resolve("docs", "developer", "api-specs", "admin-api.json")));

    private static JsonElement ResponseDataSchema(JsonDocument spec, string path, string method, string status)
    {
        var schemas = spec.RootElement.GetProperty("components").GetProperty("schemas");
        var reference = spec.RootElement.GetProperty("paths").GetProperty(path).GetProperty(method)
            .GetProperty("responses").GetProperty(status).GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("$ref").GetString()!;
        var dataReference = schemas.GetProperty(reference.Split('/')[^1]).GetProperty("properties")
            .GetProperty("data").GetProperty("$ref").GetString()!;
        return schemas.GetProperty(dataReference.Split('/')[^1]);
    }

    private static void AssertDocumentedProperties(JsonElement schema, JsonElement payload)
    {
        foreach (var property in payload.EnumerateObject())
        {
            Assert.True(schema.GetProperty("properties").TryGetProperty(property.Name, out _), property.Name);
        }
        foreach (var required in schema.GetProperty("required").EnumerateArray())
        {
            Assert.True(payload.TryGetProperty(required.GetString()!, out _), required.GetString());
        }
    }

    private static Task<(int Status, string? Location, JsonDocument Body)> ExecuteAsync(IResult result)
        => ExecuteAsync(_ => result);

    private static async Task<(int Status, string? Location, JsonDocument Body)> ExecuteAsync(Func<HttpContext, IResult> result)
    {
        using var services = new ServiceCollection().AddLogging()
            .AddHonuaJsonContexts()
            .BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = body },
        };
        await result(context).ExecuteAsync(context);
        return (context.Response.StatusCode, context.Response.Headers.Location.ToString(), JsonDocument.Parse(body.ToArray()));
    }
}
