// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Stac;

public sealed partial class StacSearchTests
{
    [IntegrationTheory]
    [InlineData("id <> 'scene-7'")]
    [InlineData("NOT (id = 'scene-7')")]
    [InlineData("id IN ('scene-7', '__ITEM_ID__')")]
    [InlineData("id NOT IN ('scene-7')")]
    [InlineData("id = '__ITEM_ID__'")]
    [InlineData("id = 'scene-7' OR id = '__ITEM_ID__'")]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_TextFilterThatANumericIdSatisfies_ReturnsTheItem(string filter)
    {
        var itemId = await InsertItemWithNumericIdAsync();

        (await SearchIdsAsync(filter, itemId)).Should().Contain(itemId);
    }

    [IntegrationTheory]
    [InlineData("id = 'scene-7'")]
    [InlineData("'scene-7' = id")]
    [InlineData("id IN ('scene-7')")]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_TextThatIsNotTheNumericId_LeavesTheItemOut(string filter)
    {
        var itemId = await InsertItemWithNumericIdAsync();

        (await SearchIdsAsync(filter, itemId)).Should().NotContain(itemId);
    }

    private async Task<string> InsertItemWithNumericIdAsync()
        => (await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"Numeric id {Guid.NewGuid():N}"))
            .ToString(CultureInfo.InvariantCulture);

    private async Task<string?[]> SearchIdsAsync(string filter, string itemId)
    {
        var expression = filter.Replace("__ITEM_ID__", itemId, StringComparison.Ordinal);
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={WebAppFixture.TestLayerId}&limit=1000&filter={Uri.EscapeDataString(expression)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        return [.. json.RootElement.GetProperty("features").EnumerateArray().Select(feature => feature.GetProperty("id").GetString())];
    }

    [IntegrationTheory]
    [InlineData("""{"include":["id","properties.start_datetime","properties.eo:cloud_cover"]}""")]
    [InlineData("""{"exclude":["properties.end_datetime","properties.eo:cloud_cover"]}""")]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_FieldsTheCollectionDoesNotHave_AreLeftOutWithoutAnError(string fields)
    {
        using var body = new StringContent(
            $$"""{"collections":["{{WebAppFixture.TestLayerId}}"],"limit":1,"fields":{{fields}}}""", Encoding.UTF8, "application/json");

        var response = await _fixture.Client.PostAsync("/stac/search", body);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        var item = json.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
        item.GetProperty("properties").TryGetProperty("eo:cloud_cover", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_SortedByTextAcrossCollections_ReturnsEveryItemOnceInOneOrder()
    {
        var suffix = $" {Guid.NewGuid():N}";
        await _fixture.InsertFeatureAsync(0, "apple" + suffix);
        await _fixture.InsertFeatureAsync(0, "Zulu" + suffix);
        await _fixture.InsertFeatureAsync(1, "banana" + suffix);
        await _fixture.InsertFeatureAsync(1, "Yak" + suffix);

        var names = new List<string>();
        var next = $"/stac/search?collections=0,1&limit=1&sortby=name&filter={Uri.EscapeDataString($"name LIKE '%{suffix}'")}";
        while (next is not null && names.Count < 10)
        {
            using var page = JsonDocument.Parse(await _fixture.Client.GetStringAsync(next));
            names.AddRange(page.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetProperty("properties").GetProperty("name").GetString()!.Replace(suffix, string.Empty, StringComparison.Ordinal)));
            next = page.RootElement.GetProperty("links").EnumerateArray()
                .Where(link => link.GetProperty("rel").GetString() == "next")
                .Select(link => link.GetProperty("href").GetString())
                .SingleOrDefault();
        }

        names.Should().Equal("Yak", "Zulu", "apple", "banana");
    }
}
