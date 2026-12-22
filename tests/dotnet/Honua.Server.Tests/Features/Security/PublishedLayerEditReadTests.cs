// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Security;

// An edit first reads the rows it is about to change, and those rows are the published layer's.
[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class PublishedLayerEditReadTests(PublishedLayerReadFixture fixture) : IClassFixture<PublishedLayerReadFixture>
{
    private const string FeatureLayer = $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0";

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_ByWhere_DeletesThePublishedRows()
    {
        var (published, other) = await InsertPairAsync("delete");

        var result = await fixture.PostFormAsync($"{FeatureLayer}/deleteFeatures", new()
        {
            ["f"] = "json",
            ["where"] = "description = 'delete'",
        });

        result.GetProperty("deleteResults").EnumerateArray().Select(static row => row.GetProperty("objectId").GetInt64())
            .Should().Equal([published], result.GetRawText());
        (await fixture.ReadNameAsync(other)).Should().Be(PublishedLayerReadFixture.OtherRow);
    }

    [IntegrationTest]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_ByWhere_UpdatesThePublishedRows()
    {
        await InsertPairAsync("calculate");

        var result = await fixture.PostFormAsync($"{FeatureLayer}/calculate", new()
        {
            ["f"] = "json",
            ["where"] = "description = 'calculate'",
            ["calcExpression"] = """[{"field":"category","value":"calculated"}]""",
        });

        result.GetProperty("updatedFeatureCount").GetInt32().Should().Be(1, result.GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_ById_UpdatesThePublishedRowsOnly()
    {
        var (published, other) = await InsertPairAsync("update");

        var result = await fixture.PostFormAsync($"{FeatureLayer}/applyEdits", new()
        {
            ["f"] = "json",
            ["rollbackOnFailure"] = "false",
            ["updates"] = JsonSerializer.Serialize(new[] { published, other }.Select(static id => new
            {
                attributes = new Dictionary<string, object> { ["objectid"] = id, ["category"] = "updated" },
            })),
        });

        result.GetProperty("updateResults").EnumerateArray().Select(static row => row.GetProperty("success").GetBoolean())
            .Should().Equal([true, false], result.GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertByKey_UpdatesThePublishedRowsOnly()
    {
        const string sharedKey = "append-key";
        var published = await fixture.InsertAsync(0, -122.75, new() { ["name"] = PublishedLayerReadFixture.PublishedRow, ["description"] = "append", ["category"] = sharedKey });
        var other = await fixture.InsertAsync(0, -122.25, new() { ["name"] = PublishedLayerReadFixture.OtherRow, ["description"] = "append", ["category"] = sharedKey });

        await fixture.PostFormAsync($"{FeatureLayer}/append", new()
        {
            ["f"] = "json",
            ["upsert"] = "true",
            ["upsertMatchingField"] = "category",
            ["edits"] = """[{"attributes":{"category":"append-key","name":"published-row","description":"appended"},"geometry":{"x":-122.5,"y":37.5}}]""",
        });

        (await fixture.ReadDescriptionAsync(published)).Should().Be("appended");
        (await fixture.ReadDescriptionAsync(other)).Should().Be("append");
    }

    private async Task<(long Published, long Other)> InsertPairAsync(string description)
        => (await fixture.InsertAsync(0, -122.75, new() { ["name"] = PublishedLayerReadFixture.PublishedRow, ["description"] = description }),
            await fixture.InsertAsync(0, -122.25, new() { ["name"] = PublishedLayerReadFixture.OtherRow, ["description"] = description }));
}
