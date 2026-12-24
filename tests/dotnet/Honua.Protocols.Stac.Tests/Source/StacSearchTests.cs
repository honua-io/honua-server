// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Collection("Database")]
[Protocol(TestProtocols.Stac)]
public sealed class StacSearchTests : IAsyncLifetime
{
    private static readonly string[] NonNumericCollectionIds = ["sentinel-2-l2a"];
    private static readonly double[] ValidThreeDimensionalBbox = [100.0, 0.0, 0.0, 105.0, 1.0, 1.0];
    private static readonly double[] InvalidThreeDimensionalBbox = [100.0, 0.0, 2.0, 105.0, 1.0, 1.0];
    private static readonly double[] OutOfRangeBbox = [200.0, 95.0, 210.0, 100.0];

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_RecordsSharedTelemetryForSearchWork()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HonuaTelemetry.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName.StartsWith("honua.stac.", StringComparison.Ordinal))
                {
                    stoppedActivities.Add(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var response = await _fixture.Client.GetAsync("/stac/search?limit=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var searchWork = stoppedActivities
            .Should()
            .ContainSingle(activity => activity.OperationName == "honua.stac.search.work")
            .Subject;
        searchWork.GetTagItem(HonuaTelemetry.Tags.Protocol).Should().Be("STAC");
        searchWork.GetTagItem(HonuaTelemetry.Tags.Operation).Should().Be("search.work");
        searchWork.GetTagItem("honua.stac.search.limit").Should().Be(1);
        searchWork.GetTagItem("honua.stac.returned").Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WhenFeatureReaderFails_RecordsSearchWorkException()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<QueryResult<Feature>>(new InvalidOperationException("reader failure")));

        var fixture = new WebAppFixture()
            .ReplaceService<IFeatureReader>(reader);

        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HonuaTelemetry.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName.StartsWith("honua.stac.", StringComparison.Ordinal))
                {
                    stoppedActivities.Add(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.Client.GetAsync("/stac/search?limit=1");

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);

            var searchWork = stoppedActivities
                .Should()
                .ContainSingle(activity => activity.OperationName == "honua.stac.search.work")
                .Subject;
            searchWork.Status.Should().Be(ActivityStatusCode.Error);
            searchWork.GetTagItem(HonuaTelemetry.Tags.Error).Should().Be(true);
            searchWork.Events.Should().Contain(e => e.Name == "exception");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_NoFilters_ReturnsItems()
    {
        var response = await _fixture.Client.GetAsync("/stac/search");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        json.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        json.RootElement.GetProperty("features").EnumerateArray().Should().NotBeEmpty();
        json.RootElement.GetProperty("context").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithLimit_RespectsLimit()
    {
        var response = await _fixture.Client.GetAsync("/stac/search?limit=2");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        var features = json.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Length.Should().BeLessThanOrEqualTo(2);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithNegativeLimit_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync("/stac/search?limit=-1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithCollections_FiltersResults()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        foreach (var item in json.RootElement.GetProperty("features").EnumerateArray())
        {
            item.GetProperty("collection").GetString().Should().Be(collectionId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithNonNumericCollectionId_IsAcceptedAndReturnsEmpty()
    {
        // STAC API Item Search: "collections" is an array of Collection ID STRINGS.
        // A non-numeric collection id that matches nothing must yield an empty result
        // set with HTTP 200 - it must NOT be rejected with 400 by integer-parsing the
        // token (the old TryParseIntegerTokenSet behaviour). This guards the GET search
        // filter path (TryParseStringTokens + MatchesCollectionId).
        var response = await _fixture.Client.GetAsync(
            "/stac/search?collections=this-collection-id-is-not-numeric");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").GetArrayLength().Should().Be(0,
            "a non-numeric collection id that matches no collection must return an empty set, not a 400");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithNonNumericCollectionId_IsAcceptedAndReturnsEmpty()
    {
        // Same contract for the POST search body path (MatchesCollectionId over string ids).
        var body = JsonSerializer.Serialize(new
        {
            collections = NonNumericCollectionIds
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").GetArrayLength().Should().Be(0,
            "a non-numeric string collection id must be accepted and filter to empty, not rejected with 400");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithStringIds_FiltersByStacItemId()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var itemId = $"stac-search-get-{Guid.NewGuid():N}";
        var featureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "STAC Search GET String ID");
        await SetFeatureAttributeAsync(featureId, "id", itemId);

        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&ids={Uri.EscapeDataString(itemId)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").EnumerateArray()
            .Should().ContainSingle(feature => feature.GetProperty("id").GetString() == itemId);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithStringIds_FiltersByStacItemId()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var itemId = $"stac-search-post-{Guid.NewGuid():N}";
        var featureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "STAC Search POST String ID");
        await SetFeatureAttributeAsync(featureId, "stac_id", itemId);
        var body = JsonSerializer.Serialize(new
        {
            collections = new[] { collectionId },
            ids = new[] { itemId }
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").EnumerateArray()
            .Should().ContainSingle(feature => feature.GetProperty("id").GetString() == itemId);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithUnsupportedExplicitGeometryCrsInFilter_ReturnsBadRequest()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var filterJson =
            """{"op":"s_intersects","args":[{"property":"geometry"},{"type":"Point","coordinates":[0,0],"crs":{"type":"name","properties":{"name":"EPSG:999999"}}}]}""";
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&filter-lang=cql2-json&filter={Uri.EscapeDataString(filterJson)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);
        problem.GetProperty("detail").GetString().Should().Contain("Unsupported explicit geometry CRS 'EPSG:999999'");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithUndeclaredQueryable_ReturnsBadRequest()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        // A property that is not part of the collection's declared queryables.
        var filter = "undeclared_property = 1";
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&filter={Uri.EscapeDataString(filter)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);
        problem.TryGetProperty("detail", out var detail).Should().BeTrue();
        detail.GetString().Should().Contain("undeclared_property");
    }

    [IntegrationTheory]
    [InlineData("id = 'scene-7'", false)]
    [InlineData("'scene-7' = id", false)]
    [InlineData("id <> 'scene-7'", true)]
    [InlineData("NOT (id = 'scene-7')", true)]
    [InlineData("id IN ('scene-7')", false)]
    [InlineData("id IN ('scene-7', '__ITEM_ID__')", true)]
    [InlineData("id NOT IN ('scene-7')", true)]
    [InlineData("id = '__ITEM_ID__'", true)]
    [InlineData("id = 'scene-7' OR id = '__ITEM_ID__'", true)]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_TextIdOnACollectionWithNumericIds_IsComparedAsADifferentId(string filter, bool matches)
    {
        var featureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"Numeric id {Guid.NewGuid():N}");
        var itemId = featureId.ToString(CultureInfo.InvariantCulture);
        var expression = filter.Replace("__ITEM_ID__", itemId, StringComparison.Ordinal);

        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={WebAppFixture.TestLayerId}&limit=1000&filter={Uri.EscapeDataString(expression)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").EnumerateArray()
            .Any(feature => feature.GetProperty("id").GetString() == itemId).Should().Be(matches);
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
    public Task SearchGet_AcrossCollections_MissingPropertyIsNull_MatchesItem()
        => AssertCrossCollectionMissingPropertyFilterAsync(
            "properties.collection_specific_field IS NULL",
            expectsItem: true);

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public Task SearchGet_AcrossCollections_OrBranchCanMatchWhenOtherPropertyIsMissing()
        => AssertCrossCollectionMissingPropertyFilterAsync(
            "properties.collection_specific_field = 1 OR id = '__ITEM_ID__'",
            expectsItem: true);

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_AcrossCollections_PreservesAndOrNotNullTruthTable()
    {
        (string Filter, bool ExpectsItem)[] cases =
        [
            ("properties.collection_specific_field IS NOT NULL", false),
            ("properties.collection_specific_field = 1 AND id = '__ITEM_ID__'", false),
            ("NOT (properties.collection_specific_field = 1)", false),
            ("NOT (properties.collection_specific_field IS NULL)", false),
            ("NOT (properties.collection_specific_field IS NOT NULL)", true)
        ];

        foreach (var (filter, expectsItem) in cases)
        {
            await AssertCrossCollectionMissingPropertyFilterAsync(filter, expectsItem);
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public Task SearchGet_AcrossCollections_WithIds_NotUnknownDoesNotMatch()
        => AssertCrossCollectionMissingPropertyFilterAsync(
            "NOT (properties.collection_specific_field = 1)",
            expectsItem: false,
            includeIds: true);

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_AcrossCollections_WithIds_TypedUnknownPreservesKleeneLogic()
    {
        _fixture.UpdateV2ResourceSchemaField(
            WebAppFixture.TestLayerId,
            new MetadataV2Field
            {
                Name = "collection_specific_geometry",
                Type = MetadataV2FieldType.Geometry,
                Nullable = true
            });
        var featureId = await _fixture.InsertFeatureAsync(1, "Cross-collection typed item B");
        var itemId = featureId.ToString(CultureInfo.InvariantCulture);
        var predicate =
            $"S_INTERSECTS(properties.collection_specific_geometry, {BuildSquarePolygonText((0d, 0d))})";
        (string Filter, bool ExpectsItem)[] cases =
        [
            (predicate, false),
            ($"NOT ({predicate})", false),
            ($"{predicate} OR id = '{itemId}'", true)
        ];

        foreach (var (filter, expectsItem) in cases)
        {
            var response = await _fixture.Client.GetAsync(
                $"/stac/search?collections=0,1&ids={Uri.EscapeDataString(itemId)}&filter-lang=cql2-text&filter={Uri.EscapeDataString(filter)}");
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
            var returnedIds = JsonElement.Parse(content)
                .GetProperty("features")
                .EnumerateArray()
                .Select(feature => feature.GetProperty("id").GetString());
            if (expectsItem)
            {
                returnedIds.Should().Contain(itemId, content);
            }
            else
            {
                returnedIds.Should().NotContain(itemId, content);
            }
        }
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

    private async Task AssertCrossCollectionMissingPropertyFilterAsync(
        string filter,
        bool expectsItem,
        bool includeIds = false)
    {
        _fixture.UpdateV2ResourceSchemaField(
            WebAppFixture.TestLayerId,
            new MetadataV2Field
            {
                Name = "collection_specific_field",
                Type = MetadataV2FieldType.Integer,
                Nullable = true
            });
        var featureId = await _fixture.InsertFeatureAsync(1, "Cross-collection item B");
        var itemId = featureId.ToString(CultureInfo.InvariantCulture);
        filter = filter.Replace("__ITEM_ID__", itemId, StringComparison.Ordinal);

        var ids = includeIds ? $"&ids={Uri.EscapeDataString(itemId)}" : string.Empty;
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections=0,1&limit=100{ids}&filter-lang=cql2-text&filter={Uri.EscapeDataString(filter)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var returnedIds = JsonElement.Parse(content)
            .GetProperty("features")
            .EnumerateArray()
            .Select(feature => feature.GetProperty("id").GetString());
        if (expectsItem)
        {
            returnedIds.Should().Contain(itemId, content);
        }
        else
        {
            returnedIds.Should().NotContain(itemId, content);
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithRegistryBackedFilterCrs_AcceptsNonDefaultCrs()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var projectedPoint = await TransformSeedPointAsync(3395);
        var filter = $"S_INTERSECTS(geometry, {BuildSquarePolygonText(projectedPoint)})";
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&filter={Uri.EscapeDataString(filter)}&filter-crs=EPSG:3395");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").EnumerateArray()
            .Should().Contain(feature => feature.GetProperty("id").GetString() == "1", content);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithRegistryBackedExplicitGeometryCrsInFilter_AcceptsNonDefaultCrs()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var projectedPoint = await TransformSeedPointAsync(3395);
        var ring = BuildSquareRing(projectedPoint);
        var filterJson = JsonSerializer.Serialize(new
        {
            op = "s_intersects",
            args = new object[]
            {
                new { property = "geometry" },
                new
                {
                    type = "Polygon",
                    coordinates = new[] { ring },
                    crs = new
                    {
                        type = "name",
                        properties = new { name = "EPSG:3395" }
                    }
                }
            }
        });
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&filter-lang=cql2-json&filter={Uri.EscapeDataString(filterJson)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("features").EnumerateArray()
            .Should().Contain(feature => feature.GetProperty("id").GetString() == "1", content);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithBody_ReturnsItems()
    {
        var body = JsonSerializer.Serialize(new
        {
            limit = 5,
            collections = new[] { WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture) }
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        json.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        json.RootElement.GetProperty("features").EnumerateArray().Should().NotBeEmpty();
        json.RootElement.GetProperty("context").GetProperty("limit")
            .GetInt32().Should().Be(5);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithInvalidSortDirection_ReturnsBadRequest()
    {
        var body = JsonSerializer.Serialize(new
        {
            collections = new[] { WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture) },
            sortby = new[] { new { field = "name", direction = "sideways" } }
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Invalid sort direction");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithBbox_ReturnsFilteredResults()
    {
        var body = JsonSerializer.Serialize(new
        {
            bbox = new[] { -180.0, -90.0, 180.0, 90.0 },
            limit = 5
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        json.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithThreeDimensionalBbox_ReturnsItems()
    {
        var response = await _fixture.Client.GetAsync("/stac/search?bbox=100,0,0,105,1,1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithInvalidThreeDimensionalBbox_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync("/stac/search?bbox=100,0,2,105,1,1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithOutOfRangeBbox_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync("/stac/search?bbox=200,95,210,100");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithThreeDimensionalBbox_ReturnsItems()
    {
        var body = JsonSerializer.Serialize(new
        {
            bbox = ValidThreeDimensionalBbox
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithInvalidThreeDimensionalBbox_ReturnsBadRequest()
    {
        var body = JsonSerializer.Serialize(new
        {
            bbox = InvalidThreeDimensionalBbox
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithOutOfRangeBbox_ReturnsBadRequest()
    {
        var body = JsonSerializer.Serialize(new
        {
            bbox = OutOfRangeBbox
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_AllItemsHaveStacFields()
    {
        var body = JsonSerializer.Serialize(new { limit = 3 });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        foreach (var item in json.RootElement.GetProperty("features").EnumerateArray())
        {
            item.GetProperty("type").GetString().Should().Be("Feature");
            item.GetProperty("stac_version").GetString().Should().Be("1.0.0");
            item.GetProperty("properties").TryGetProperty("datetime", out _).Should().BeTrue();
            item.GetProperty("links").EnumerateArray().Should().NotBeEmpty();
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithRfc3339DatetimeForms_ReturnsItems()
    {
        var datetimes = new[]
        {
            "2023-01-02T00:00:00Z",
            "2023-01-02t00:00:00z",
            "2023-01-02T00:00:00+00:00",
            "../2023-01-05T12:00:00-10:00",
            "/2020-01-01T00:00:00Z",
            "2020-01-01T00:00:00Z/",
            "2023-01-02T00:00:00+00:00/2023-01-05t12:00:00z"
        };

        foreach (var datetime in datetimes)
        {
            var response = await _fixture.Client.GetAsync(
                $"/stac/search?collections={WebAppFixture.TestLayerId}&datetime={Uri.EscapeDataString(datetime)}");

            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithInvalidRfc3339DatetimeForms_ReturnsBadRequest()
    {
        var datetimes = new[]
        {
            "1985-04-12",
            "1985-12-12T23:20:50.52",
            "1937-01-01T12:00:27.87+0100",
            "1985-04-12T23:20:50,52Z",
            "1986-04-12T23:20:50.52Z/1985-04-12T23:20:50.52Z"
        };

        foreach (var datetime in datetimes)
        {
            var response = await _fixture.Client.GetAsync(
                $"/stac/search?collections={WebAppFixture.TestLayerId}&datetime={Uri.EscapeDataString(datetime)}");

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithValidatorFieldsSyntax_ProjectsTopLevelFields()
    {
        var fieldsValues = new[]
        {
            "-geometry",
            "-properties,+properties.name",
            "+geometry,-geometry"
        };

        foreach (var fields in fieldsValues)
        {
            var response = await _fixture.Client.GetAsync(
                $"/stac/search?collections={WebAppFixture.TestLayerId}&limit=1&fields={Uri.EscapeDataString(fields)}");

            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
            var json = JsonDocument.Parse(content);
            var item = json.RootElement.GetProperty("features").EnumerateArray().First();

            if (fields == "-geometry")
            {
                // Exclude mode: geometry is explicitly excluded; other required fields remain.
                item.TryGetProperty("geometry", out _).Should().BeFalse();
                item.TryGetProperty("id", out _).Should().BeTrue();
                item.TryGetProperty("assets", out _).Should().BeTrue();
            }
            else if (fields == "-properties,+properties.name")
            {
                // include mode auto-seeds required fields, so geometry IS present even
                // though the caller only explicitly included properties.name.
                item.TryGetProperty("geometry", out _).Should().BeTrue("geometry is a required STAC field and must be present in include mode");
                item.TryGetProperty("id", out _).Should().BeTrue("id is a required STAC field and must be present in include mode");
                item.TryGetProperty("stac_version", out _).Should().BeTrue("stac_version is a required STAC field and must be present in include mode");
                item.GetProperty("properties").TryGetProperty("name", out _).Should().BeTrue();
            }
            else
            {
                // include mode with +geometry,-geometry — required fields (all 8) must
                // always be present; the prior ContainSingle() assertion was testing the bug.
                item.TryGetProperty("geometry", out _).Should().BeTrue("geometry is required");
                item.TryGetProperty("id", out _).Should().BeTrue("id is required");
                item.TryGetProperty("stac_version", out _).Should().BeTrue("stac_version is required");
                item.TryGetProperty("type", out _).Should().BeTrue("type is required");
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithPropertiesPrefixedTopLevelName_ProjectsNestedProperty()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var runId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var stacId = $"fields-{runId}";
        var nestedId = $"nested-{runId}";
        var featureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"fields {runId}");
        _fixture.UpdateV2ResourceSchemaField(
            WebAppFixture.TestLayerId,
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.String, Nullable = true });
        await SetFeatureAttributeAsync(featureId, "stac_id", stacId);
        await SetFeatureAttributeAsync(featureId, "id", nestedId);

        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&ids={stacId}&limit=1&fields=%2Bproperties.id");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var json = JsonDocument.Parse(content);
        var item = json.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
        // top-level 'id' is a required STAC field and must always be returned in
        // include mode; the prior BeFalse() assertion was validating the bug.
        item.TryGetProperty("id", out _).Should().BeTrue("id is a required STAC item field and must be present in include mode");
        var properties = item.GetProperty("properties");
        properties.EnumerateObject().Select(property => property.Name).Should().Contain("id");
        properties.GetProperty("id").GetString().Should().Be(nestedId);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WithSortBy_ReturnsHonuaSortedItems()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var runId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var firstId = $"sort-a-{runId}";
        var secondId = $"sort-z-{runId}";
        var firstFeatureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"aaa sort {runId}");
        var secondFeatureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"zzz sort {runId}");
        await SetFeatureAttributeAsync(firstFeatureId, "stac_id", firstId);
        await SetFeatureAttributeAsync(secondFeatureId, "stac_id", secondId);

        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&ids={firstId},{secondId}&sortby=-name&limit=2");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var json = JsonDocument.Parse(content);
        var names = json.RootElement.GetProperty("features")
            .EnumerateArray()
            .Select(feature => feature.GetProperty("properties").GetProperty("name").GetString())
            .ToArray();
        names.Should().Equal($"zzz sort {runId}", $"aaa sort {runId}");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WhenMorePagesExist_EmitsConformantPostNextLink()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var runId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var firstId = $"page-a-{runId}";
        var secondId = $"page-b-{runId}";
        var firstFeatureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"aaa page {runId}");
        var secondFeatureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"zzz page {runId}");
        await SetFeatureAttributeAsync(firstFeatureId, "stac_id", firstId);
        await SetFeatureAttributeAsync(secondFeatureId, "stac_id", secondId);

        var page1Body = JsonSerializer.Serialize(new
        {
            collections = new[] { collectionId },
            ids = new[] { firstId, secondId },
            sortby = new[] { new { field = "name", direction = "asc" } },
            limit = 1
        });

        using var page1BodyContent = new StringContent(page1Body, Encoding.UTF8, "application/json");
        var page1Response = await _fixture.Client.PostAsync("/stac/search", page1BodyContent);

        var page1Content = await page1Response.Content.ReadAsStringAsync();
        page1Response.StatusCode.Should().Be(HttpStatusCode.OK, page1Content);

        var page1Json = JsonDocument.Parse(page1Content);
        page1Json.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(2);
        page1Json.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);

        var page1Ids = page1Json.RootElement.GetProperty("features")
            .EnumerateArray()
            .Select(feature => feature.GetProperty("id").GetString())
            .ToArray();
        page1Ids.Should().HaveCount(1);

        // The POST next link must be a spec-conformant POST link with a merge body.
        var nextLink = page1Json.RootElement.GetProperty("links")
            .EnumerateArray()
            .Single(link => link.GetProperty("rel").GetString() == "next");
        nextLink.GetProperty("method").GetString().Should().Be("POST");
        nextLink.GetProperty("merge").GetBoolean().Should().BeTrue();
        nextLink.GetProperty("href").GetString().Should().EndWith("/stac/search");
        var token = nextLink.GetProperty("body").GetProperty("token").GetString();
        token.Should().NotBeNullOrWhiteSpace();

        // Follow the next link by merging its body token into the original request body.
        var page2Body = JsonSerializer.Serialize(new
        {
            collections = new[] { collectionId },
            ids = new[] { firstId, secondId },
            sortby = new[] { new { field = "name", direction = "asc" } },
            limit = 1,
            token
        });

        using var page2BodyContent = new StringContent(page2Body, Encoding.UTF8, "application/json");
        var page2Response = await _fixture.Client.PostAsync("/stac/search", page2BodyContent);

        var page2Content = await page2Response.Content.ReadAsStringAsync();
        page2Response.StatusCode.Should().Be(HttpStatusCode.OK, page2Content);

        var page2Json = JsonDocument.Parse(page2Content);
        var page2Ids = page2Json.RootElement.GetProperty("features")
            .EnumerateArray()
            .Select(feature => feature.GetProperty("id").GetString())
            .ToArray();
        page2Ids.Should().HaveCount(1);

        // Page 2 must be a genuinely different item, not a repeat of page 1.
        page2Ids[0].Should().NotBe(page1Ids[0]);
        new[] { page1Ids[0], page2Ids[0] }.Should().BeEquivalentTo(new[] { firstId, secondId });

        // The second (final) page must not advertise a further next link.
        page2Json.RootElement.GetProperty("links")
            .EnumerateArray()
            .Should().NotContain(link => link.GetProperty("rel").GetString() == "next");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithInvalidPaginationToken_ReturnsBadRequest()
    {
        var body = JsonSerializer.Serialize(new
        {
            collections = new[] { WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture) },
            token = "not-a-valid-token"
        });

        using var bodyContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/stac/search", bodyContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_IncludeMode_PropertyOnlyInclude_RequiredFieldsAlwaysPresent()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);

        // Request only a property-path include — the eight required STAC item fields must
        // still be returned even though they were not mentioned in the include list.
        var response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&limit=1&fields=%2Bproperties.name");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var json = JsonDocument.Parse(content);
        var item = json.RootElement.GetProperty("features").EnumerateArray().Should().NotBeEmpty().And.Subject.First();

        // Every required STAC item field must be present regardless of the property-only include.
        item.TryGetProperty("id", out _).Should().BeTrue("id is a required STAC item field (BH2-009)");
        item.TryGetProperty("type", out _).Should().BeTrue("type is a required STAC item field (BH2-009)");
        item.TryGetProperty("stac_version", out _).Should().BeTrue("stac_version is a required STAC item field (BH2-009)");
        item.TryGetProperty("links", out _).Should().BeTrue("links is a required STAC item field (BH2-009)");
        item.TryGetProperty("assets", out _).Should().BeTrue("assets is a required STAC item field (BH2-009)");
        item.TryGetProperty("properties", out _).Should().BeTrue("properties is a required STAC item field (BH2-009)");

        // The requested property must also be present.
        item.GetProperty("properties").TryGetProperty("name", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_CanonicalStacFields_AreAcceptedByFieldsAndSort()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);

        var datetimeFieldsResponse = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&limit=1&fields=%2Bproperties.datetime");
        var datetimeFieldsContent = await datetimeFieldsResponse.Content.ReadAsStringAsync();
        datetimeFieldsResponse.StatusCode.Should().Be(HttpStatusCode.OK, datetimeFieldsContent);
        using (var datetimeFieldsJson = JsonDocument.Parse(datetimeFieldsContent))
        {
            var item = datetimeFieldsJson.RootElement.GetProperty("features").EnumerateArray().First();
            item.GetProperty("properties").TryGetProperty("datetime", out _).Should().BeTrue();
        }

        var idFieldsResponse = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&limit=1&fields=%2Bid");
        var idFieldsContent = await idFieldsResponse.Content.ReadAsStringAsync();
        idFieldsResponse.StatusCode.Should().Be(HttpStatusCode.OK, idFieldsContent);
        using (var idFieldsJson = JsonDocument.Parse(idFieldsContent))
        {
            idFieldsJson.RootElement.GetProperty("features").EnumerateArray().First()
                .GetProperty("id").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var sortField in new[] { "datetime", "properties.datetime", "id" })
        {
            var response = await _fixture.Client.GetAsync(
                $"/stac/search?collections={collectionId}&limit=1&sortby={sortField}");
            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        }
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/search")]
    public async Task SearchGet_WhenMorePagesExist_GetNextLinkIsFollowable()
    {
        var collectionId = WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture);
        var runId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var firstId = $"nextlink-a-{runId}";
        var secondId = $"nextlink-b-{runId}";
        var firstFeatureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"aaa nextlink {runId}");
        var secondFeatureId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"zzz nextlink {runId}");
        await SetFeatureAttributeAsync(firstFeatureId, "stac_id", firstId);
        await SetFeatureAttributeAsync(secondFeatureId, "stac_id", secondId);

        // Request page 1 with limit=1 so a next-link is generated.
        var page1Response = await _fixture.Client.GetAsync(
            $"/stac/search?collections={collectionId}&ids={Uri.EscapeDataString(firstId)},{Uri.EscapeDataString(secondId)}&sortby=name&limit=1");

        var page1Content = await page1Response.Content.ReadAsStringAsync();
        page1Response.StatusCode.Should().Be(HttpStatusCode.OK, page1Content);

        var page1Json = JsonDocument.Parse(page1Content);
        page1Json.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(2);
        page1Json.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);

        // The GET next-link must be a plain URL (not a POST merge body).
        var nextLink = page1Json.RootElement.GetProperty("links")
            .EnumerateArray()
            .Should().Contain(link => link.GetProperty("rel").GetString() == "next")
            .Subject;

        // the next-link URL should contain `collections=N` with a literal comma
        // as the ID separator (not %2C). The href must be followable as a GET request.
        var href = nextLink.GetProperty("href").GetString();
        href.Should().NotBeNull();

        // Follow the next-link directly to verify page 2 is returned correctly.
        var page2Response = await _fixture.Client.GetAsync(new Uri(href!).PathAndQuery);

        var page2Content = await page2Response.Content.ReadAsStringAsync();
        page2Response.StatusCode.Should().Be(HttpStatusCode.OK, page2Content);

        var page2Json = JsonDocument.Parse(page2Content);
        var page2Ids = page2Json.RootElement.GetProperty("features")
            .EnumerateArray()
            .Select(f => f.GetProperty("id").GetString())
            .ToArray();
        page2Ids.Should().HaveCount(1);

        // Page 2 must contain the second item, not a repeat of page 1.
        var page1Ids = page1Json.RootElement.GetProperty("features")
            .EnumerateArray()
            .Select(f => f.GetProperty("id").GetString())
            .ToArray();
        page2Ids[0].Should().NotBe(page1Ids[0]);
        new[] { page1Ids[0], page2Ids[0] }.Should().BeEquivalentTo(new[] { firstId, secondId });
    }

    private static double[][] BuildSquareRing((double X, double Y) point, double halfSize = 1d)
        =>
        [
            [point.X - halfSize, point.Y - halfSize],
            [point.X + halfSize, point.Y - halfSize],
            [point.X + halfSize, point.Y + halfSize],
            [point.X - halfSize, point.Y + halfSize],
            [point.X - halfSize, point.Y - halfSize]
        ];

    private static string BuildSquarePolygonText((double X, double Y) point, double halfSize = 1d)
    {
        var ring = BuildSquareRing(point, halfSize);
        return FormattableString.Invariant(
            $"POLYGON(({ring[0][0]} {ring[0][1]}, {ring[1][0]} {ring[1][1]}, {ring[2][0]} {ring[2][1]}, {ring[3][0]} {ring[3][1]}, {ring[4][0]} {ring[4][1]}))");
    }

    private async Task<(double X, double Y)> TransformSeedPointAsync(int targetSrid)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                ST_X(ST_Transform(geometry, @targetSrid)),
                ST_Y(ST_Transform(geometry, @targetSrid))
            FROM features
            WHERE layer_id = @layerId AND objectid = @objectId;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("objectId", 1L);
        command.Parameters.AddWithValue("targetSrid", targetSrid);

        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.GetDouble(1));
    }

    private async Task SetFeatureAttributeAsync(long featureId, string attributeName, string attributeValue)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE features
            SET attributes = attributes || jsonb_build_object(@attributeName, @attributeValue)
            WHERE objectid = @featureId;
            """;
        command.Parameters.AddWithValue("attributeName", attributeName);
        command.Parameters.AddWithValue("attributeValue", attributeValue);
        command.Parameters.AddWithValue("featureId", featureId);
        await command.ExecuteNonQueryAsync();
    }
}
