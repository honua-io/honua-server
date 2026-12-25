// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// Expected values are the seeded rows of the test layer and its related layer in tests/seed/server.yaml.
[Collection("Database")]
[Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
public sealed class SeededLayerOperationTests(SeededLayerOperationFixture fixture) : IClassFixture<SeededLayerOperationFixture>
{
    private const string UniqueNames = """{"type":"uniqueValueDef","uniqueValueFields":["name"]}""";

    private sealed record Answer(Action<JsonElement> Verify, params (string Name, string Value)[] Parameters);

    private static readonly Answer UniqueNameRenderer = new(
        static root => RendererValues(root)
            .Should().BeEquivalentTo("Test Feature", "Another Feature", "Third Feature", "Fourth Feature", "Fifth Feature"),
        ("classificationDef", UniqueNames));

    private static readonly Answer FeatureOneAttachments = new(
        static root =>
        {
            var group = root.GetProperty("attachmentGroups").EnumerateArray().Should().ContainSingle().Subject;
            group.GetProperty("parentObjectId").GetInt64().Should().Be(1);
            group.GetProperty("attachmentInfos").EnumerateArray()
                .Select(static info => (info.GetProperty("name").GetString(), info.GetProperty("size").GetInt32()))
                .Should().BeEquivalentTo(
                [
                    ("test1.txt", AttachmentTestData.SeededTextFileBytes.Length),
                    ("test2.jpg", AttachmentTestData.SeededImageFileBytes.Length),
                ]);
        },
        ("objectIds", "1"));

    private static readonly Answer RejectedSql = new(
        static root => root.GetProperty("isValidSQL").GetBoolean().Should().BeFalse(),
        ("sql", "INVALID %%%"), ("sqlType", "where"));

    private static readonly Dictionary<string, Answer> Answers = new()
    {
        ["FeatureServer/0/generateRenderer"] = UniqueNameRenderer,
        ["MapServer/0/generateRenderer"] = UniqueNameRenderer,
        ["MapServer/generateRenderer"] = new(
            static root => RendererValues(root)
                .Should().BeEquivalentTo("Related Feature 1", "Related Feature 2", "Related Feature 3", "Related Feature 4"),
            ("classificationDef", UniqueNames), ("layer", "1")),
        ["FeatureServer/0/queryAttachments"] = FeatureOneAttachments,
        ["MapServer/0/queryAttachments"] = FeatureOneAttachments,
        ["FeatureServer/validateSQL"] = RejectedSql,
        ["FeatureServer/0/validateSQL"] = RejectedSql,
        ["FeatureServer/0/queryBins"] = new(
            static root => root.FeatureAttributes().Select(static bin => bin.GetProperty("count").GetInt64()).Should().BeEquivalentTo([3L, 2L]),
            ("bin", """{"classificationBin":{"field":"category"}}""")),
        ["FeatureServer/0/queryDateBins"] = new(
            static root => root.FeatureAttributes().Select(static bin => bin.GetProperty("count").GetInt64()).Should().BeEquivalentTo([1L, 3L, 1L]),
            ("binField", "timestamp"), ("bin", """{"calendarBin":{"unit":"month"}}""")),
        ["FeatureServer/0/queryTopFeatures"] = new(
            static root => root.ObjectIds().Should().BeEquivalentTo([5L, 4L]),
            ("where", "1=1"), ("outFields", "*"),
            ("topFilter", """{"groupByFields":"category","topCount":1,"orderByFields":"objectid desc"}""")),
        ["FeatureServer/0/queryRelatedRecords"] = new(
            static root => root.GetProperty("relatedRecordGroups").EnumerateArray()
                .SelectMany(static group => group.GetProperty("relatedRecords").EnumerateArray().Select(record =>
                    (Origin: group.GetProperty("objectId").GetInt64(), Related: record.GetProperty("attributes").GetProperty("objectid").GetInt64())))
                .Should().BeEquivalentTo([(1L, 101L), (1L, 102L), (2L, 103L), (2L, 104L)]),
            ("objectIds", "1,2"), ("relationshipId", "1"), ("outFields", "*")),
        ["MapServer/find"] = new(
            static root =>
            {
                var match = root.GetProperty("results").EnumerateArray().Should().ContainSingle().Subject;
                match.GetProperty("foundFieldName").GetString().Should().Be("name");
                match.GetProperty("value").GetString().Should().Be("Test Feature");
            },
            ("searchText", "Test Feature"), ("contains", "false"), ("searchFields", "name"), ("layers", "0")),
        ["MapServer/query"] = new(
            static root => root.ObjectIds().Should().Equal(101L),
            ("layerId", "1"), ("where", "1=1"), ("outFields", "*"), ("inSR", "4326"), ("geometryType", "esriGeometryEnvelope"),
            ("geometry", """{"xmin":-122.45,"ymin":37.55,"xmax":-122.35,"ymax":37.65}""")),
    };

    private static IEnumerable<string?> RendererValues(JsonElement root)
        => root.GetProperty("uniqueValueInfos").EnumerateArray().Select(static info => info.GetProperty("value").GetString());

    public static TheoryData<string> OperationPaths => new(Answers.Keys);

    [IntegrationTheory]
    [MemberData(nameof(OperationPaths))]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/generateRenderer")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/generateRenderer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/generateRenderer")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/{layerId}/generateRenderer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateRenderer")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/generateRenderer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/queryAttachments")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/{layerId}/queryAttachments")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/validateSQL")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/validateSQL")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/validateSQL")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/validateSQL")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryBins")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBins")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryTopFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryTopFeatures")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/find")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/find")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/query")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/query")]
    public async Task LayerOperation_GetAndPost_ReturnsTheSeededValues(string operation)
    {
        var path = $"/rest/services/{WebAppFixture.TestServiceId}/{operation}";
        var answer = Answers[operation];
        var parameters = answer.Parameters.Append((Name: "f", Value: "json"))
            .Select(static parameter => KeyValuePair.Create(parameter.Name, (string?)parameter.Value)).ToArray();

        using var read = await fixture.App.Client.GetAsync(QueryHelpers.AddQueryString(path, parameters));
        answer.Verify(await read.ReadGeoServicesSuccessAsync());

        using var form = new FormUrlEncodedContent(parameters!);
        using var posted = await fixture.App.Client.PostAsync(path, form);
        answer.Verify(await posted.ReadGeoServicesSuccessAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Find)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/find")]
    public async Task FindPost_PartOfAValueWithoutContains_ReturnsNoResult()
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["searchText"] = "Test",
            ["contains"] = "false",
            ["searchFields"] = "name",
            ["layers"] = "0",
            ["f"] = "json",
        });
        using var response = await fixture.App.Client.PostAsync($"/rest/services/{WebAppFixture.TestServiceId}/MapServer/find", form);

        (await response.ReadGeoServicesSuccessAsync()).GetProperty("results").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/{featureId}")]
    public async Task FeatureResource_StoredObjectId_ReturnsThatRow()
    {
        using var response = await fixture.App.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/{WebAppFixture.TestLayerId}/2?f=json");

        var attributes = (await response.ReadGeoServicesSuccessAsync()).GetProperty("feature").GetProperty("attributes");
        attributes.GetProperty("objectid").GetInt64().Should().Be(2);
        attributes.GetProperty("name").GetString().Should().Be("Another Feature");
    }
}

public sealed class SeededLayerOperationFixture : IAsyncLifetime
{
    private const long FeatureWithAttachments = 1;

    public WebAppFixture App { get; } = new WebAppFixture().UsePrivateDatabase().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        await AttachmentTestData.SeedAsync(
            App.Postgres, App.GetService<ICloudFileStorage>(), WebAppFixture.TestLayerId, FeatureWithAttachments);
    }

    public async Task DisposeAsync()
    {
        await AttachmentTestData.CleanupAsync(
            App.Postgres, App.GetService<ICloudFileStorage>(), WebAppFixture.TestLayerId, FeatureWithAttachments);
        await App.DisposeAsync();
    }
}
