// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
public sealed class OgcFeaturesRequiredRowsTests : IAsyncLifetime
{
    private const string Items = "/ogc/features/collections/1/items?f=json";
    private const string Table = "survey_points";
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        _fixture.ReplaceService<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions { Query = new QueryLimits { MaxOffset = 2 } }));
        await _fixture.InitializeAsync();
        // The published identifier runs against the storage key, so a page keyed by the wrong one is out of order.
        await _fixture.Postgres.ExecuteAsync($"""
            CREATE TABLE {Table} (
                gid bigint PRIMARY KEY, objectid bigint NOT NULL UNIQUE, geom geometry(Geometry, 4326),
                name text, observed_at timestamptz
            );
            INSERT INTO {Table} VALUES
                (1, 50, ST_SetSRID(ST_MakePoint(10, 10), 4326), 'inside', '2025-01-10'),
                (2, 40, ST_SetSRID(ST_MakePoint(50, 50), 4326), 'outside', '2025-03-10'),
                (3, 30, NULL, 'no geometry', '2025-01-20'),
                (4, 20, ST_SetSRID(ST_MakePoint(11, 11), 4326), 'no date', NULL),
                (5, 10, ST_GeomFromText('GEOMETRYCOLLECTION(POINT(12 12), LINESTRING(12 12, 13 13))', 4326), 'two shapes', '2025-03-20');
            """, _fixture.CurrentSchema!);
        BindSource();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("datetime=2025-01-01T00:00:00Z/2025-02-01T00:00:00Z", "inside", "no geometry", "no date")]
    [InlineData("datetime=2025-01-10T00:00:00Z", "inside", "no date")]
    [InlineData("datetime=../2025-02-01T00:00:00Z", "inside", "no geometry", "no date")]
    [InlineData("bbox=0,0,20,20&datetime=2025-01-10T00:00:00Z", "inside", "no date")]
    [InlineData("bbox=0,0,20,20&name=no date", "no date")]
    [InlineData("filter=S_INTERSECTS(geom, BBOX(0,0,20,20))", "inside", "no date", "two shapes")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_SelectedByTime_KeepsFeaturesWithoutADate(string selection, params string[] expected)
    {
        using var page = JsonDocument.Parse(await _fixture.Client.GetStringAsync($"{Items}&limit=100&{selection}"));

        Names(page.RootElement).Should().BeEquivalentTo(expected);
        page.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(expected.Length);
    }

    [IntegrationTheory]
    [InlineData("json", "", "\"id\":10,")]
    [InlineData("gml", "", "gml:id=\"feature_10\"")]
    [InlineData("gml", "&properties=name", "gml:id=\"feature_10\"")]
    [InlineData("csv", "", "\n10,")]
    [InlineData("csv", "&properties=name", "\n10,")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_PastTheOffsetLimit_ContinuesFromTheLastPublishedIdentifier(string format, string selection, string firstPage)
    {
        var bodies = new List<string>();
        var next = $"/ogc/features/collections/1/items?f={format}&limit=1{selection}";
        while (next is not null && bodies.Count < 10)
        {
            using var response = await _fixture.Client.GetAsync(next);
            bodies.Add(await response.Content.ReadAsStringAsync());
            response.StatusCode.Should().Be(HttpStatusCode.OK, bodies[^1]);
            next = NextFromHeader(response) ?? (format == "json" ? Next([], bodies[^1]) : null);
        }

        bodies[0].Should().Contain(firstPage);
        string[] names = ["inside", "outside", "no geometry", "no date", "two shapes"];
        names.Select(name => bodies.Count(body => body.Contains(name, StringComparison.Ordinal))).Should().AllBeEquivalentTo(1);
        bodies.Should().HaveCount(names.Length);
        bodies.Where(_ => selection.Length > 0).Should().NotContain(body => body.Contains("objectid", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CsvPage_LinksItselfItsAlternatesAndTheNextPage()
    {
        using var first = await _fixture.Client.GetAsync("/ogc/features/collections/1/items?f=csv&limit=2");
        using var last = await _fixture.Client.GetAsync("/ogc/features/collections/1/items?f=csv&limit=100");

        var links = string.Join(',', first.Headers.GetValues("Link"));
        links.Should().Contain("rel=\"self\"").And.Contain("rel=\"alternate\"").And.Contain("rel=\"next\"");
        string.Join(',', last.Headers.GetValues("Link")).Should().NotContain("rel=\"next\"");
        (await first.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(3);
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CsvGeometryCollection_KeepsItsMembers()
    {
        var csv = await _fixture.Client.GetStringAsync("/ogc/features/collections/1/items?f=csv&limit=100&name=two%20shapes");

        csv.Replace("\"\"", "\"", StringComparison.Ordinal).Should().Contain("\"type\":\"GeometryCollection\"")
            .And.Contain("\"geometries\":[").And.Contain("\"type\":\"LineString\"");
    }

    [IntegrationTheory]
    [InlineData("""{"collections":["1"],"filter":{"op":"=","args":[{"property":"name"},"inside"]}}""", "inside")]
    [InlineData("""{"collections":["1"],"filter":"name = 'inside' OR name = 'outside'","sortby":["-name"]}""", "outside", "inside")]
    [InlineData("""{"collections":["1"],"properties":["name"],"limit":1,"sortby":["name"]}""", "inside")]
    [Endpoint("POST /ogc/features/query")]
    public async Task PostQuery_WithTheFilterInTheBody_SelectsAsTheItemsResourceDoes(string body, params string[] expected)
    {
        using var response = await PostQueryAsync("/ogc/features/query", body);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var page = JsonDocument.Parse(content);
        Names(page.RootElement).Should().Equal(expected);
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/query")]
    public async Task PostQuery_NextLink_ReturnsTheNextPageOfTheSameBody()
    {
        const string body = """{"collections":["1"],"filter":"name LIKE '%side'","limit":1,"sortby":["name"]}""";
        using var first = JsonDocument.Parse(await (await PostQueryAsync("/ogc/features/query", body)).Content.ReadAsStringAsync());

        var next = first.RootElement.GetProperty("links").EnumerateArray().Single(link => link.GetProperty("rel").GetString() == "next");
        next.GetProperty("method").GetString().Should().Be("POST");
        using var second = await PostQueryAsync(next.GetProperty("href").GetString()!, body);

        Names(first.RootElement).Should().Equal("inside");
        using var page = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Names(page.RootElement).Should().Equal("outside");
    }

    [IntegrationTheory]
    [InlineData("""{"filter":"name = 'inside'"}""")]
    [InlineData("""{"collections":["1","2"]}""")]
    [InlineData("""{"collections":["1"],"where":"1=1"}""")]
    [InlineData("""{"collections":["1"],"filter":5}""")]
    [InlineData("""{"collections":["1"],"properties":["GEOMETRY"]}""")]
    [InlineData("""{"collections":["1"],"properties":["geometry","geometry"]}""")]
    [InlineData("""{"collections":["1"],"properties":[null]}""")]
    [InlineData("""{"collections":["1"],"properties":["name",null]}""")]
    [InlineData("""{"collections":["1"],"properties":[""]}""")]
    [InlineData("[]")]
    [Endpoint("POST /ogc/features/query")]
    public async Task PostQuery_WithABodyItCannotAnswer_IsRefused(string body)
    {
        using var response = await PostQueryAsync("/ogc/features/query", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTheory]
    [InlineData("http://www.opengis.net/def/crs/OGC/0/CRS84h")]
    [InlineData("http://www.opengis.net/def/crs/OGC/1.3/CRS84h")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CollectionWithHeights_AcceptsTheCrsWithHeights(string crs)
    {
        using var collection = JsonDocument.Parse(await _fixture.Client.GetStringAsync("/ogc/features/collections/1?f=json"));
        using var response = await _fixture.Client.GetAsync($"{Items}&bbox=9,9,10.5,10.5&bbox-crs={crs}&crs={crs}");

        collection.RootElement.GetProperty("crs").EnumerateArray().Select(uri => uri.GetString())
            .Should().Contain("http://www.opengis.net/def/crs/OGC/0/CRS84h");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.GetValues("Content-Crs").Should().Equal("<http://www.opengis.net/def/crs/OGC/0/CRS84h>");
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/query")]
    public async Task PostQuery_PolygonTooLongForAnAddress_SelectsByIt()
    {
        var circle = string.Join(',', Enumerable.Range(0, 1001).Select(step => FormattableString.Invariant(
            $"{10 + Math.Cos(step % 1000 * Math.PI / 500):F9} {10 + Math.Sin(step % 1000 * Math.PI / 500):F9}")));
        var body = $$"""{"collections":["1"],"filter":"S_INTERSECTS(geom, POLYGON(({{circle}})))"}""";

        using var response = await PostQueryAsync("/ogc/features/query", body);

        body.Length.Should().BeGreaterThan(20_000);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var page = JsonDocument.Parse(content);
        Names(page.RootElement).Should().Equal("inside");
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/query")]
    public async Task PostQuery_WithATrailingSlash_AnswersAsWithoutIt()
    {
        using var response = await PostQueryAsync("/ogc/features/query/", """{"collections":["1"],"filter":"name = 'inside'"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_SelectedByTime_LeavesOutFeaturesWithoutADate()
    {
        using var response = await PostQueryAsync(
            "/ogc/features/collections/1/aggregate?datetime=2025-01-10T00:00:00Z", """{"figures":{"total":{"kind":"count"}}}""");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var figures = JsonDocument.Parse(content);
        figures.RootElement.GetProperty("figures").GetProperty("total").GetProperty("value").GetInt64().Should().Be(1);
    }

    private Task<HttpResponseMessage> PostQueryAsync(string address, string body)
        => _fixture.Client.PostAsync(address, new StringContent(body, Encoding.UTF8, "application/json"));

    private static string[] Names(JsonElement page)
        => [.. page.GetProperty("features").EnumerateArray().Select(feature => feature.GetProperty("properties").GetProperty("name").GetString()!)];

    private static string? Next(List<string> names, string content)
    {
        using var page = JsonDocument.Parse(content);
        names.AddRange(Names(page.RootElement));
        return page.RootElement.GetProperty("links").EnumerateArray()
            .Where(link => link.GetProperty("rel").GetString() == "next")
            .Select(link => link.GetProperty("href").GetString())
            .SingleOrDefault();
    }

    private static string? NextFromHeader(HttpResponseMessage response)
        => response.Headers.TryGetValues("Link", out var values)
            ? values.SelectMany(value => value.Split(", <"))
                .Where(link => link.Contains("rel=\"next\"", StringComparison.Ordinal))
                .Select(link => link.TrimStart('<').Split('>')[0])
                .SingleOrDefault()
            : null;

    private void BindSource()
    {
        var schema = _fixture.CurrentSchema!;
        var graph = ProviderSmokeGraph.Build(Table, "unregistered", "postgis");
        var resource = graph.Resources.Single();
        var binding = graph.StorageBindings.Single();
        var options = new Dictionary<string, JsonElement>(binding.Options)
        {
            ["schemaName"] = JsonSerializer.SerializeToElement(schema),
            ["tableName"] = JsonSerializer.SerializeToElement(Table),
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("gid"),
            ["sourceBacked"] = JsonSerializer.SerializeToElement(true)
        };
        MetadataV2Field[] fields =
        [
            .. resource.SchemaFields.Where(field => field.Name is "objectid" or "name"),
            resource.SchemaFields.Single(field => field.Name == "geom") with { Nullable = true },
            new() { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Nullable = true }
        ];
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>().SetGraph(graph with
        {
            Resources =
            [
                resource with
                {
                    SchemaFields = fields,
                    Display = new MetadataV2ObjectDisplay { HasZ = true },
                    Spatial = resource.Spatial! with { GeometryType = MetadataV2GeometryType.Unknown },
                    Temporal = new MetadataV2ObjectTemporal { StartTimeField = "observed_at" }
                }
            ],
            StorageBindings = [binding with { Options = options }]
        }, schema: schema);
    }
}
