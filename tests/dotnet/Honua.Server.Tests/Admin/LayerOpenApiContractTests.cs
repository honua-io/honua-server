// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed class LayerOpenApiContractTests
{
    public static TheoryData<string, Type> LayerModels() => new()
    {
        { "PublishLayerRequest", typeof(PublishLayerRequest) },
        { "PublishedLayerSummary", typeof(PublishedLayerSummary) },
        { "LayerPublishAcceptedResponse", typeof(LayerPublishAcceptedResponse) },
        { "LayerPublishJobStatusResponse", typeof(LayerPublishJobStatusResponse) },
        { "LayerExtentRefreshSummary", typeof(LayerExtentRefreshResult) },
        { "LayerExtentRefreshLayerSummary", typeof(LayerExtentRefreshLayerResult) },
        { "MaterializedFeatureRefreshSummary", typeof(MaterializedFeatureRefreshResult) },
        { "LayerMetadataResponse", typeof(LayerMetadataResponse) },
        { "LayerMetadataEditingPolicyResponse", typeof(LayerMetadataEditingPolicyResponse) },
        { "LayerMetadataDisplayResponse", typeof(LayerMetadataDisplayResponse) },
        { "LayerDisplayResponse", typeof(LayerDisplayResponse) },
        { "LayerSpatialResponse", typeof(LayerSpatialResponse) },
        { "LayerStatusResponse", typeof(LayerStatusResponse) },
        { "LayerProtocolsResponse", typeof(LayerProtocolsResponse) },
        { "LayerFieldConfigurationResponse", typeof(LayerFieldConfigurationResponse) },
    };

    [UnitTheory]
    [MemberData(nameof(LayerModels))]
    public void AdminOpenApi_LayerModelProperties_MatchServerTypeInBothDirections(string schemaName, Type modelType)
    {
        using var spec = LoadSpec();
        var documented = spec.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty(schemaName).GetProperty("properties")
            .EnumerateObject()
            .Select(property => property.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var actual = WirePropertyNames(modelType);

        Assert.Equal(actual, documented);
    }

    [UnitTest]
    public void AdminOpenApi_LayerNullableAndNestedFields_MatchSchema()
    {
        using var spec = LoadSpec();
        var schemas = spec.RootElement.GetProperty("components").GetProperty("schemas");
        var summaryProps = schemas.GetProperty("PublishedLayerSummary").GetProperty("properties");
        Assert.True(summaryProps.GetProperty("serviceLayerIndex").GetProperty("nullable").GetBoolean());
        Assert.True(summaryProps.GetProperty("metadataRevision").GetProperty("nullable").GetBoolean());

        var publishProps = schemas.GetProperty("PublishLayerRequest").GetProperty("properties");
        Assert.True(publishProps.GetProperty("serviceLayerIndex").GetProperty("nullable").GetBoolean());

        var refreshProps = schemas.GetProperty("MaterializedFeatureRefreshSummary").GetProperty("properties");
        Assert.Equal("array", refreshProps.GetProperty("unpublishedSourceColumns").GetProperty("type").GetString());

        var displayProps = schemas.GetProperty("LayerDisplayResponse").GetProperty("properties");
        Assert.True(displayProps.GetProperty("timeInfo").GetProperty("nullable").GetBoolean());
    }

    [UnitTest]
    public void LayerPublishWire_RoundTripsNullableServiceLayerIndexAndMetadataRevision()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = LayerPublishingJsonContext.Default };
        using var nullJson = JsonDocument.Parse(JsonSerializer.Serialize(CreateSummary(null, null), options));
        Assert.Equal(JsonValueKind.Null, nullJson.RootElement.GetProperty("serviceLayerIndex").ValueKind);
        Assert.Equal(JsonValueKind.Null, nullJson.RootElement.GetProperty("metadataRevision").ValueKind);

        using var populatedJson = JsonDocument.Parse(JsonSerializer.Serialize(CreateSummary(2, 9), options));
        Assert.Equal(2, populatedJson.RootElement.GetProperty("serviceLayerIndex").GetInt32());
        Assert.Equal(9, populatedJson.RootElement.GetProperty("metadataRevision").GetInt64());

        var withIndex = JsonSerializer.Deserialize(
            """{"schema":"public","table":"roads","layerName":"Roads","serviceLayerIndex":3}""",
            LayerPublishingJsonContext.Default.PublishLayerRequest);
        Assert.Equal(3, withIndex?.ServiceLayerIndex);

        var withoutIndex = JsonSerializer.Deserialize(
            """{"schema":"public","table":"roads","layerName":"Roads"}""",
            LayerPublishingJsonContext.Default.PublishLayerRequest);
        Assert.Null(withoutIndex?.ServiceLayerIndex);
    }

    [UnitTest]
    public void UpdateAccessPolicyRequest_OpenApiSpec_DeclaresExpectedMetadataEtagAndConflict()
    {
        using var spec = LoadSpec();
        var root = spec.RootElement;
        var props = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("UpdateAccessPolicyRequest").GetProperty("properties");

        Assert.True(props.TryGetProperty("expectedMetadataEtag", out var etag));
        Assert.Equal("string", etag.GetProperty("type").GetString());
        Assert.True(etag.GetProperty("nullable").GetBoolean());
        Assert.Contains("GET /services/{serviceName}/settings", etag.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.True(root.GetProperty("paths").GetProperty("/services/{serviceName}/access-policy")
            .GetProperty("put").GetProperty("responses").TryGetProperty("409", out _));
    }

    private static PublishedLayerSummary CreateSummary(int? serviceLayerIndex, long? metadataRevision) => new()
    {
        StorageLayerId = 1,
        ServiceLayerIndex = serviceLayerIndex,
        MetadataRevision = metadataRevision,
        LayerName = "Roads",
        Schema = "public",
        Table = "roads",
        GeometryType = "LineString",
        ServiceName = "roads",
    };

    private static string[] WirePropertyNames(Type modelType)
        => modelType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetMethod is not null)
            .Where(property => property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition != JsonIgnoreCondition.Always)
            .Select(property => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static JsonDocument LoadSpec()
        => JsonDocument.Parse(File.ReadAllText(RepositoryPaths.Resolve("docs", "developer", "api-specs", "admin-api.json")));
}
