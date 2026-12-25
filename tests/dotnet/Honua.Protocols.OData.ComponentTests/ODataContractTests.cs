// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Honua.Protocols.OData.ComponentTests;

[Trait("Category", "Integration")]
[Trait("Tier", "Integration")]
public sealed class ODataContractTests(ODataComponentFixture fixture) : IClassFixture<ODataComponentFixture>
{
    private const string Features = "/odata/Layers(0)/Features";

    [Fact]
    public async Task MetadataAndSeededQueries_ExposeRealCatalogAndSpatialPipeline()
    {
        using var metadata = await fixture.Client.GetAsync("/odata/$metadata");
        metadata.StatusCode.Should().Be(HttpStatusCode.OK);
        (await metadata.Content.ReadAsStringAsync()).Should().Contain("EntityType").And.Contain("Feature");
        using var service = await fixture.Client.GetAsync("/odata");
        service.StatusCode.Should().Be(HttpStatusCode.OK);
        using var query = await GetJsonAsync(Features + "?$filter=population%20gt%201000000&$orderby=population%20desc&$count=true");
        query.RootElement.GetProperty("@odata.count").GetInt64().Should().Be(4);
        query.RootElement.GetProperty("value").EnumerateArray().Select(x => Attributes(x).GetProperty("name").GetString())
            .Should().Equal("Los Angeles", "Phoenix");
        var spatial = "geo.intersects(Geometry, geography'POLYGON((-122.5 37.7,-122.3 37.7,-122.3 37.85,-122.5 37.85,-122.5 37.7))')";
        using var result = await GetJsonAsync(Features + "?$filter=" + Uri.EscapeDataString(spatial));
        result.RootElement.GetProperty("value").EnumerateArray().Should().Contain(x => Attributes(x).GetProperty("name").GetString() == "San Francisco");
    }

    [Fact]
    public async Task Paging_RespectsServerLimitAndPreservesDistinctRows()
    {
        string? next = Features + "?$orderby=ObjectId&$top=5";
        var ids = new List<long>();
        for (var page = 0; next is not null && page < 8; page++)
        {
            using var result = await GetJsonAsync(next);
            var values = result.RootElement.GetProperty("value").EnumerateArray().ToArray();
            values.Length.Should().BeLessThanOrEqualTo(2);
            ids.AddRange(values.Select(x => x.GetProperty("ObjectId").GetInt64()));
            next = result.RootElement.TryGetProperty("@odata.nextLink", out var link) ? link.GetString() : null;
        }
        next.Should().BeNull("paging must terminate");
        ids.Should().HaveCount(5).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task CrudAndEtags_UseCanonicalEditAndConcurrencyPipeline()
    {
        var name = "pilot-" + Guid.NewGuid().ToString("N");
        using var createPayload = ODataContent(new { Attributes = new { name, population = 12345 }, Geometry = new { type = "Point", coordinates = new[] { -122.0, 37.0 } } });
        using var created = await fixture.Client.PostAsync(Features, createPayload);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var createdEtag = Assert.IsType<string>(created.Headers.ETag?.ToString());
        createdEtag.Should().NotBeNullOrEmpty();
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("ObjectId").GetInt64();
        var path = $"/odata/Features(LayerId=0,ObjectId={id})";
        try
        {
            using var read = await fixture.Client.GetAsync(path);
            read.StatusCode.Should().Be(HttpStatusCode.OK);
            var etag = read.Headers.ETag?.ToString();
            etag.Should().NotBeNullOrEmpty();
            etag.Should().Be(createdEtag);
            using var conditional = new HttpRequestMessage(HttpMethod.Get, path);
            conditional.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var unchanged = await fixture.Client.SendAsync(conditional);
            unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
            using var patch = new HttpRequestMessage(HttpMethod.Patch, path) { Content = ODataContent(new { Attributes = new { name, population = 54321 } }) };
            patch.Headers.TryAddWithoutValidation("If-Match", createdEtag);
            using var updated = await fixture.Client.SendAsync(patch);
            updated.IsSuccessStatusCode.Should().BeTrue(await updated.Content.ReadAsStringAsync());
            using var stale = new HttpRequestMessage(HttpMethod.Patch, path) { Content = ODataContent(new { Attributes = new { population = 1 } }) };
            stale.Headers.TryAddWithoutValidation("If-Match", etag);
            using var rejected = await fixture.Client.SendAsync(stale);
            rejected.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
            using var final = await GetJsonAsync(path);
            Attributes(final.RootElement).GetProperty("population").GetInt64().Should().Be(54321);
        }
        finally
        {
            await DeleteWithCurrentEtagAsync(path);
        }
        using var missing = await fixture.Client.GetAsync(path);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ConditionalBatchUpdate_UsesThePublicReadSnapshot()
    {
        using var payload = ODataContent(new { Attributes = new { name = "batch-" + Guid.NewGuid().ToString("N"), population = 12345 } });
        using var created = await fixture.Client.PostAsync(Features, payload);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("ObjectId").GetInt64();
        var path = $"/odata/Features(LayerId=0,ObjectId={id})";
        try
        {
            await AssertConditionalBatchUpdateAsync(path);
        }
        finally
        {
            await DeleteWithCurrentEtagAsync(path);
        }
    }

    [Fact]
    public async Task AtomicBatchFailure_DoesNotPersistEarlierCreate()
    {
        var name = "rollback-" + Guid.NewGuid().ToString("N");
        var batch = new
        {
            requests = new object[]
            {
                new { id = "1", method = "POST", url = "Layers(0)/Features", atomicityGroup = "a", headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" }, body = new { Attributes = new { name, population = 42 } } },
                new { id = "2", method = "PATCH", url = "Features(LayerId=0,ObjectId=9223372036854775806)", atomicityGroup = "a", headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" }, body = new { Attributes = new { population = 1 } } }
            }
        };
        using var batchPayload = ODataContent(batch);
        using var response = await fixture.Client.PostAsync("/odata/$batch", batchPayload);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var statuses = result.RootElement.GetProperty("responses").EnumerateArray()
            .ToDictionary(x => x.GetProperty("id").GetString()!, x => x.GetProperty("status").GetInt32());
        statuses.Should().HaveCount(2);
        statuses["1"].Should().Be(424, "the earlier create must be rolled back with its atomicity group");
        statuses["2"].Should().Be(404, "the authenticated update targets a nonexistent feature");
        using var remaining = await GetJsonAsync(Features + "?$filter=" + Uri.EscapeDataString($"name eq '{name}'"));
        remaining.RootElement.GetProperty("value").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("Layers?$orderby=", "id")]
    [InlineData("Layers(0)/Features?$apply=groupby((name))&$orderby=", "name")]
    public async Task BatchedSort_AcceptsUpToTheSortTermLimit(string url, string field)
    {
        var atTheLimit = await GetInBatchAsync(url + string.Join(',', Enumerable.Repeat(field, 100)));
        var overTheLimit = await GetInBatchAsync(url + string.Join(',', Enumerable.Repeat(field, 101)));

        atTheLimit.Status.Should().Be(200, atTheLimit.Body);
        overTheLimit.Status.Should().Be(400, overTheLimit.Body);
        overTheLimit.Body.Should().Contain("$orderby accepts at most 100 sort terms.");
    }

    [Fact]
    public async Task PayloadLimits_RejectOversizedEditsBeforeMutation()
    {
        using var payload = ODataContent(new { Attributes = new { name = new string('x', 8192) } });
        using var response = await fixture.Client.PostAsync(Features, payload);
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task AuthenticationAndErrors_PreserveDenialAndProtocolEnvelope()
    {
        using var deniedPayload = ODataContent(new { Attributes = new { name = "denied" } });
        using var denied = await fixture.Anonymous.PostAsync(Features, deniedPayload);
        denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var invalid = await fixture.Client.GetAsync(Features + "?$filter=population%20eq%20(");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var error = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
        error.RootElement.TryGetProperty("error", out _).Should().BeTrue();
        using var negative = await fixture.Client.GetAsync(Features + "?$top=-1");
        negative.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task DeleteWithCurrentEtagAsync(string path)
    {
        using var current = await fixture.Client.GetAsync(path);
        current.StatusCode.Should().Be(HttpStatusCode.OK);
        var currentEtag = Assert.IsType<string>(current.Headers.ETag?.ToString());
        currentEtag.Should().NotBeNullOrEmpty();
        using var delete = new HttpRequestMessage(HttpMethod.Delete, path);
        delete.Headers.TryAddWithoutValidation("If-Match", currentEtag);
        using var deleted = await fixture.Client.SendAsync(delete);
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private async Task AssertConditionalBatchUpdateAsync(string path)
    {
        using var current = await fixture.Client.GetAsync(path);
        var etag = Assert.IsType<string>(current.Headers.ETag?.ToString());
        etag.Should().NotBeNullOrEmpty();
        (await BatchUpdateAsync(path, etag, 98765)).Should().BeInRange(200, 299);
        (await BatchUpdateAsync(path, etag, 1)).Should().Be(412);
        using var final = await GetJsonAsync(path);
        Attributes(final.RootElement).GetProperty("population").GetInt64().Should().Be(98765);
    }

    private async Task<int> BatchUpdateAsync(string path, string etag, int population)
    {
        using var payload = ODataContent(new
        {
            requests = new[]
            {
                new { id = "conditional", method = "PATCH", url = path, atomicityGroup = "conditional",
                    headers = new Dictionary<string, string> { ["Content-Type"] = "application/json", ["If-Match"] = etag },
                    body = new { Attributes = new { population } } }
            }
        });
        using var response = await fixture.Client.PostAsync("/odata/$batch", payload);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return result.RootElement.GetProperty("responses")[0].GetProperty("status").GetInt32();
    }

    private async Task<(int Status, string Body)> GetInBatchAsync(string url)
    {
        using var payload = ODataContent(new { requests = new[] { new { id = "1", method = "GET", url } } });
        using var response = await fixture.Client.PostAsync("/odata/$batch", payload);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var item = result.RootElement.GetProperty("responses")[0];
        return (item.GetProperty("status").GetInt32(), item.GetProperty("body").ToString());
    }

    private static StringContent ODataContent<T>(T value)
        => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private async Task<JsonDocument> GetJsonAsync(string path)
    {
        using var response = await fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static JsonElement Attributes(JsonElement feature)
    {
        if (!feature.TryGetProperty("Attributes", out var attributes)) return feature;
        if (attributes.ValueKind != JsonValueKind.String) return attributes;
        using var document = JsonDocument.Parse(attributes.GetString()!);
        return document.RootElement.Clone();
    }
}
