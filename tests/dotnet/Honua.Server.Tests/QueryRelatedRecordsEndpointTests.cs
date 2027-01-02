// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database.CoreFeatureStore")]
public sealed partial class QueryRelatedRecordsEndpointTests : IClassFixture<QueryRelatedRecordsEndpointTests.ReadOnlyProHost>, IAsyncLifetime
{
    // The class host by default; a case that writes switches to its own private host.
    private WebAppFixture _fixture;
    private WebAppFixture? _mutableFixture;
    private const string TestServiceId = "test";
    private const int TestLayerId = 0;
    private const int TestRelationshipId = 1;
    private const int MaxRequestAttempts = 3;
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromMinutes(5);

    public QueryRelatedRecordsEndpointTests(ReadOnlyProHost host) => _fixture = host.Fixture;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _mutableFixture?.DisposeAsync() ?? Task.CompletedTask;

    private static async Task StartEditableProFixtureAsync(WebAppFixture fixture)
    {
        await fixture.InitializeAsync();
        fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
    }

    private async Task UseMutableFixtureAsync()
    {
        _mutableFixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await StartEditableProFixtureAsync(_mutableFixture);
        _fixture = _mutableFixture;
    }

    // Related-record GET queries only read, so they share one Pro host per class.
    public sealed class ReadOnlyProHost : IAsyncLifetime
    {
        public WebAppFixture Fixture { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

        public Task InitializeAsync() => StartEditableProFixtureAsync(Fixture);

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    #region Success Cases

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithValidParameters_ReturnsRelatedFeatures()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1,2&relationshipId={TestRelationshipId}");

        // Assert
        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotBeNullOrEmpty();

        // Deserialize and validate response structure
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().NotBeNull();
        queryResponse.RelatedRecordGroups.Should().HaveCount(2); // Two object IDs requested

        // GSR queryRelatedRecords contract: field/geometry metadata is at the
        // response top level, and each group's relatedRecords is a flat array.
        queryResponse.Fields.Should().NotBeNull();
        queryResponse.Fields.Should().Contain(f => f.Name == "objectid");
        queryResponse.ObjectIdFieldName.Should().Be("objectid");

        // Seeded relationship: origin objectid 1 -> related 101,102; origin objectid 2 -> related 103,104.
        RelatedIds(queryResponse, originObjectId: 1L).Should().BeEquivalentTo(new long[] { 101, 102 });
        RelatedIds(queryResponse, originObjectId: 2L).Should().BeEquivalentTo(new long[] { 103, 104 });

        // Validate flat-array feature structure
        var allRecords = queryResponse.RelatedRecordGroups.SelectMany(group => group.RelatedRecords!).ToArray();
        allRecords.Should().HaveCount(4);
        allRecords.Should().OnlyContain(feature => feature.Attributes != null && feature.Attributes.ContainsKey("objectid"));
        allRecords.Should().OnlyContain(feature => feature.Geometry != null);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_RelatedRecordsIsFlatArrayPerEsriSpec()
    {
        // The relatedRecords member must be a FLAT array of records (the
        // GSR client SDKs reads relatedRecords.length), not a nested
        // FeatureSet object. Assert the raw JSON shape rather than the typed model.
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}");

        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var root = jsonDoc.RootElement;

        // Field/geometry metadata lives at the top level per the GSR spec.
        root.GetProperty("fields").ValueKind.Should().Be(JsonValueKind.Array);
        root.GetProperty("objectIdFieldName").GetString().Should().Be("objectid");

        var groups = root.GetProperty("relatedRecordGroups");
        groups.ValueKind.Should().Be(JsonValueKind.Array);
        groups.GetArrayLength().Should().Be(1);

        var group = groups[0];
        group.GetProperty("objectId").GetInt64().Should().Be(1L);

        var relatedRecords = group.GetProperty("relatedRecords");
        relatedRecords.ValueKind.Should().Be(JsonValueKind.Array,
            "the Esri queryRelatedRecords spec defines relatedRecords as a flat array");

        relatedRecords.GetArrayLength().Should().Be(2, "seeded origin objectid 1 relates to records 101 and 102");
        foreach (var record in relatedRecords.EnumerateArray())
        {
            record.ValueKind.Should().Be(JsonValueKind.Object);
            record.GetProperty("attributes").ValueKind.Should().Be(JsonValueKind.Object);
            // A flat record must NOT itself be a FeatureSet (no nested features array).
            record.TryGetProperty("features", out _).Should().BeFalse();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithHighObjectId_ResolvesRelatedRecords()
    {
        await UseMutableFixtureAsync();
        // queryRelatedRecords must resolve related records for ANY
        // origin object-id magnitude, not just the low seeded ids. Build the fixture in
        // the arrange step against the unmodified shared seed: insert a NEW origin feature
        // into the editable layer 0 (the server assigns a high auto-incremented object id),
        // then insert a child into layer 1 whose related_id points at that assigned origin
        // object id (relationship 1: layer0.objectid -> layer1.related_id). Querying related
        // records for the freshly assigned (non-low) origin object id exercises the
        // FeatureDataAccess high-oid SQL/grouping fix end-to-end. The created rows are
        // cleaned up at the end so the shared seed is unperturbed.
        long originObjectId = 0;
        long childObjectId = 0;
        try
        {
            // Arrange: add an origin feature to layer 0; capture the server-assigned oid.
            originObjectId = await AddFeatureAsync(
                TestLayerId,
                attributes: """{ "name": "High Oid Origin" }""",
                geometry: """{ "x": -122.35, "y": 37.55 }""");
            originObjectId.Should().BeGreaterThan(0);

            // Arrange: add a child to layer 1 referencing the origin via related_id.
            childObjectId = await AddFeatureAsync(
                layerId: 1,
                attributes: $$"""{ "name": "High Oid Child", "related_id": {{originObjectId}} }""",
                geometry: """{ "x": -122.36, "y": 37.56 }""");
            childObjectId.Should().BeGreaterThan(0);

            // Act
            var response = await GetWithRetryAsync(
                $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds={originObjectId}&relationshipId={TestRelationshipId}");

            // Assert
            response.Be200Ok();

            var content = await response.Content.ReadAsStringAsync();
            var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
                content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

            queryResponse.Should().NotBeNull();
            queryResponse!.RelatedRecordGroups.Should().HaveCount(1);

            var group = queryResponse.RelatedRecordGroups[0];
            group.ObjectId.Should().Be(originObjectId);
            group.RelatedRecords.Should().NotBeNull();
            group.RelatedRecords!.Should().NotBeEmpty(
                "the high object-id origin has a child referencing it");
            group.RelatedRecords.Should().Contain(r =>
                ReadAttributeAsInt64(r.Attributes.GetValueOrDefault("objectid")) == childObjectId);
        }
        finally
        {
            // Clean up so the shared seed/database state is unperturbed for other tests.
            if (childObjectId > 0)
            {
                await DeleteFeatureAsync(layerId: 1, childObjectId);
            }

            if (originObjectId > 0)
            {
                await DeleteFeatureAsync(TestLayerId, originObjectId);
            }
        }
    }

    private static long[] RelatedIds(QueryRelatedRecordsResponse response, long originObjectId)
        => response.RelatedRecordGroups
            .Single(group => group.ObjectId == originObjectId)
            .RelatedRecords!
            .Select(record => ReadAttributeAsInt64(record.Attributes.GetValueOrDefault("objectid")))
            .ToArray();

    private static long ReadAttributeAsInt64(object? value) => value switch
    {
        JsonElement element when element.ValueKind == JsonValueKind.Number => element.GetInt64(),
        JsonElement element when element.ValueKind == JsonValueKind.String &&
            long.TryParse(element.GetString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        IConvertible convertible => Convert.ToInt64(convertible, System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException($"Unsupported objectid attribute value: {value?.GetType().Name ?? "null"}")
    };

    private async Task<long> AddFeatureAsync(int layerId, string attributes, string geometry)
    {
        var payload = $$"""
            {
              "features": [
                {
                  "attributes": {{attributes}},
                  "geometry": {{geometry}}
                }
              ]
            }
            """;

        using var client = _fixture.CreateClient(c => c.Timeout = _requestTimeout);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{layerId}/addFeatures",
            content);
        response.Be200Ok();

        var body = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(body);
        var addResults = jsonDoc.RootElement.GetProperty("addResults");
        addResults.GetArrayLength().Should().Be(1);
        var addResult = addResults[0];
        addResult.GetProperty("success").GetBoolean().Should().BeTrue();
        return addResult.GetProperty("objectId").GetInt64();
    }

    private async Task DeleteFeatureAsync(int layerId, long objectId)
    {
        using var client = _fixture.CreateClient(c => c.Timeout = _requestTimeout);
        // Bodyless delete: objectIds is supplied in the query string.
        await client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{layerId}/deleteFeatures?objectIds={objectId}&f=json",
            content: null);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithSingleObjectId_ReturnsOneGroup()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}");

        // Assert
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().HaveCount(1);
        queryResponse.RelatedRecordGroups[0].ObjectId.Should().Be(1L);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithWhereClause_FiltersRelatedRecords()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&where=name='Related Feature 1'");

        // Assert
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().HaveCount(1);

        var relatedRecords = queryResponse.RelatedRecordGroups[0].RelatedRecords;
        relatedRecords.Should().ContainSingle("only record 101 is named 'Related Feature 1'");
        ReadAttributeAsInt64(relatedRecords![0].Attributes.GetValueOrDefault("objectid")).Should().Be(101L);
        relatedRecords[0].Attributes.Should().ContainKey("name");
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithOutFields_AlwaysIncludesObjectId()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&outFields=name");

        // Assert
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        var relatedRecords = queryResponse!.RelatedRecordGroups[0].RelatedRecords;

        relatedRecords.Should().HaveCount(2, "seeded origin objectid 1 relates to records 101 and 102");
        relatedRecords!.Should().AllSatisfy(f =>
            f.Attributes.Keys.Should().BeEquivalentTo(new[] { "objectid", "name" }));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithMalformedOutFieldsDelimiter_Returns400()
    {
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&outFields=objectid,,name");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithReturnGeometryFalse_ReturnsNoGeometry()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&returnGeometry=false");

        // Assert
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        var relatedRecords = queryResponse!.RelatedRecordGroups[0].RelatedRecords;

        relatedRecords?.Should().AllSatisfy(f => f.Geometry.Should().BeNull());

        // With returnGeometry=false the top-level geometry metadata is suppressed.
        queryResponse.GeometryType.Should().BeNull();
        queryResponse.SpatialReference.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithReturnTrueCurves_AcceptsRequest()
    {
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&returnTrueCurves=true");

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotContain("Unsupported query parameters");
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithResultRecordCount_LimitsResults()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&resultRecordCount=1");

        // Assert
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        var relatedRecords = queryResponse!.RelatedRecordGroups[0].RelatedRecords;

        relatedRecords.Should().NotBeNull();
        relatedRecords!.Length.Should().BeLessThanOrEqualTo(1);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithReturnCountOnly_ReturnsCountsWithoutRecords()
    {
        // ReturnCountOnly returns a per-source-object count instead of the
        // related-record attributes/geometry.
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1,2&relationshipId={TestRelationshipId}&returnCountOnly=true");

        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var root = jsonDoc.RootElement;

        var groups = root.GetProperty("relatedRecordGroups");
        groups.ValueKind.Should().Be(JsonValueKind.Array);
        groups.GetArrayLength().Should().Be(2);

        foreach (var group in groups.EnumerateArray())
        {
            group.TryGetProperty("count", out var count).Should().BeTrue(
                "returnCountOnly groups carry a count");
            count.GetInt64().Should().BeGreaterThanOrEqualTo(0);
            group.TryGetProperty("relatedRecords", out _).Should().BeFalse(
                "returnCountOnly suppresses the per-record payload");
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithOrderByFields_ReturnsSortedRecords()
    {
        // OrderByFields sorts the related records of each source object.
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&orderByFields={Uri.EscapeDataString("name DESC")}");

        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        var relatedRecords = queryResponse!.RelatedRecordGroups[0].RelatedRecords;

        if (relatedRecords is { Length: > 1 })
        {
            var names = relatedRecords
                .Select(r => r.Attributes.TryGetValue("name", out var value) ? value?.ToString() : null)
                .Where(name => name is not null)
                .ToArray();

            names.Should().BeInDescendingOrder();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_OrderByFieldsWithPaging_PagesInTheRequestedOrder()
    {
        await UseMutableFixtureAsync();
        var originObjectId = await AddFeatureAsync(
            TestLayerId,
            attributes: """{ "name": "Ordered Origin" }""",
            geometry: """{ "x": -122.35, "y": 37.55 }""");
        var childIdsByName = new Dictionary<string, long>(StringComparer.Ordinal);
        // Names run opposite to insertion, so object-id order and name order disagree.
        foreach (var index in Enumerable.Range(0, 10).Reverse())
        {
            var name = $"ordered-child-{index:D2}";
            childIdsByName[name] = await AddFeatureAsync(
                layerId: 1,
                attributes: $$"""{ "name": "{{name}}", "related_id": {{originObjectId}} }""",
                geometry: """{ "x": -122.36, "y": 37.56 }""");
        }

        var firstPage = await ReadRelatedObjectIdsAsync(originObjectId, "resultRecordCount=3");
        var secondPage = await ReadRelatedObjectIdsAsync(originObjectId, "resultRecordCount=3&resultOffset=3");
        var withoutSortField = await ReadRelatedObjectIdsAsync(originObjectId, "resultRecordCount=3&outFields=objectid");

        long[] ExpectedIds(params int[] indexes) => [.. indexes.Select(index => childIdsByName[$"ordered-child-{index:D2}"])];
        firstPage.Should().Equal(ExpectedIds(0, 1, 2));
        secondPage.Should().Equal(ExpectedIds(3, 4, 5));
        withoutSortField.Should().Equal(ExpectedIds(0, 1, 2));
    }

    private async Task<long[]> ReadRelatedObjectIdsAsync(long originObjectId, string paging)
    {
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds={originObjectId}" +
            $"&relationshipId={TestRelationshipId}&orderByFields={Uri.EscapeDataString("name ASC")}&{paging}");
        response.Be200Ok();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            await response.Content.ReadAsStringAsync(), FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);
        return [.. queryResponse!.RelatedRecordGroups.Single().RelatedRecords!
            .Select(record => ReadAttributeAsInt64(record.Attributes.GetValueOrDefault("objectid")))];
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithUnknownOrderByField_Returns400()
    {
        // OrderByFields is validated against the related layer schema.
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&orderByFields=does_not_exist");

        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("orderByFields");
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithPostRequest_ReturnsRelatedFeatures()
    {
        await UseMutableFixtureAsync();
        // Arrange
        var requestBody = JsonSerializer.Serialize(new
        {
            objectIds = "1,2",
            relationshipId = TestRelationshipId,
            returnGeometry = true,
            f = "json"
        });

        // Act
        var response = await PostJsonWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords",
            requestBody);

        // Assert
        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var responseContent = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            responseContent, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().HaveCount(2);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecordsPost_WithQueryStringParametersAndBodyOverrides_MergesParameters()
    {
        using var client = _fixture.CreateClient(c => c.Timeout = _requestTimeout);
        using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("objectIds", "1")]);

        var response = await client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?f=json&relationshipId={TestRelationshipId}&outSR=3857&objectIds=2",
            content);

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var responseContent = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            responseContent, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.SpatialReference.Should().NotBeNull();
        queryResponse.SpatialReference!.Wkid.Should().Be(3857);
        queryResponse.RelatedRecordGroups.Should().ContainSingle(group => group.ObjectId == 1L);
        RelatedIds(queryResponse, originObjectId: 1L).Should().BeEquivalentTo(new long[] { 101, 102 });
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        await UseMutableFixtureAsync();
        var requestBody = JsonSerializer.Serialize(new
        {
            objectIds = "1,2",
            relationshipId = TestRelationshipId,
            returnGeometry = true,
            f = "json"
        });

        using var client = _fixture.CreateClient(c => c.Timeout = _requestTimeout);
        using var content = new StringContent(requestBody, Encoding.UTF8, "text/plain");

        var response = await client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords",
            content);

        await response.AssertGeoServicesErrorAsync(415, 500);
        var responseContent = await response.Content.ReadAsStringAsync();
        responseContent.Should().Contain("Unsupported Media Type");
    }

    private async Task<HttpResponseMessage> GetWithRetryAsync(
        string requestUri,
        int maxAttempts = MaxRequestAttempts)
    {
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var client = _fixture.CreateClient(c => c.Timeout = _requestTimeout);
            try
            {
                return await client.GetAsync(requestUri);
            }
            catch (Exception ex) when (ShouldRetryRequest(ex, attempt, maxAttempts))
            {
                await Task.Delay(GetRetryDelay(attempt));
            }
        }

        throw new InvalidOperationException("GET retry loop terminated unexpectedly.");
    }

    private async Task<HttpResponseMessage> PostJsonWithRetryAsync(
        string requestUri,
        string requestBody,
        int maxAttempts = MaxRequestAttempts)
    {
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var client = _fixture.CreateClient(c => c.Timeout = _requestTimeout);
            using var content = new StringContent(requestBody, Encoding.UTF8, "application/json");
            try
            {
                return await client.PostAsync(requestUri, content);
            }
            catch (Exception ex) when (ShouldRetryRequest(ex, attempt, maxAttempts))
            {
                await Task.Delay(GetRetryDelay(attempt));
            }
        }

        throw new InvalidOperationException("POST retry loop terminated unexpectedly.");
    }

    private static bool ShouldRetryRequest(Exception exception, int attempt, int maxAttempts)
    {
        if (attempt >= maxAttempts)
        {
            return false;
        }

        return exception is TaskCanceledException or HttpRequestException;
    }

    private static TimeSpan GetRetryDelay(int attempt) => TimeSpan.FromMilliseconds(250 * attempt);

    #endregion

    #region Error Cases

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithMissingObjectIds_Returns400()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?relationshipId={TestRelationshipId}");

        // Assert
        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("code").GetInt32().Should().Be(400);
        errorElement.GetProperty("message").GetString().Should().Be("Bad Request");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("objectIds or globalIds parameter is required"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithMissingRelationshipId_Returns400()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1,2");

        // Assert
        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("code").GetInt32().Should().Be(400);
        errorElement.GetProperty("message").GetString().Should().Be("Bad Request");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("relationshipId parameter is required"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithInvalidObjectIds_Returns400()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=invalid,abc&relationshipId={TestRelationshipId}");

        // Assert
        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("message").GetString().Should().Be("Bad Request");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("Invalid objectId"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithMalformedObjectIdsDelimiter_Returns400()
    {
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1,,2&relationshipId={TestRelationshipId}");

        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("message").GetString().Should().Be("Bad Request");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("Invalid objectId"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithInvalidRelationshipId_Returns400()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1,2&relationshipId=invalid");

        // Assert
        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("message").GetString().Should().Be("Bad Request");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("relationshipId must be an integer"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithTooManyObjectIds_Returns400()
    {
        var objectIds = string.Join(",", Enumerable.Range(1, 1001));
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds={objectIds}&relationshipId={TestRelationshipId}");

        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var details = jsonDoc.RootElement.GetProperty("error").GetProperty("details")
            .EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty);
        details.Should().Contain(detail => detail.Contains("objectIds parameter exceeds the maximum of 1000 values"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithNonExistentService_Returns404()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/nonexistent/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}");

        // Assert
        await response.AssertGeoServicesErrorAsync(404);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("code").GetInt32().Should().Be(404);
        errorElement.GetProperty("message").GetString().Should().Be("Not Found");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("Service 'nonexistent' not found"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithNonExistentLayer_Returns404()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/999/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}");

        // Assert
        await response.AssertGeoServicesErrorAsync(404);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("message").GetString().Should().Be("Not Found");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain("Service layer was not found.");
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithNonExistentRelationship_Returns404()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId=999");

        // Assert
        await response.AssertGeoServicesErrorAsync(404);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("message").GetString().Should().Be("Not Found");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("Relationship 999 not found for layer"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithExcessiveResultRecordCount_Returns400()
    {
        // Act - Request more than maximum allowed
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&resultRecordCount=99999");

        // Assert
        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Query parameters exceed configured limits");
    }

    #endregion

    #region Format Validation

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_ResponseValidatesAgainstGeoServicesSchema()
    {
        // Act
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}");

        // Assert
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        // Validate GeoServices REST JSON schema compliance for related records
        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().NotBeNull();

        foreach (var group in queryResponse.RelatedRecordGroups)
        {
            group.ObjectId.Should().BeGreaterThanOrEqualTo(0);

            if (group.RelatedRecords != null)
            {
                foreach (var feature in group.RelatedRecords)
                {
                    feature.Attributes.Should().NotBeNull();
                    feature.Attributes.Should().ContainKey("objectid");

                    if (feature.Geometry != null)
                    {
                        feature.Geometry.X.Should().NotBe(0);
                        feature.Geometry.Y.Should().NotBe(0);
                        feature.Geometry.SpatialReference.Should().NotBeNull();
                        feature.Geometry.SpatialReference!.Wkid.Should().BeGreaterThan(0);
                    }
                }
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithOutSrParameter_ReturnsRequestedSpatialReference()
    {
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&outSR=4326");

        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();

        // outSR is reflected in the top-level spatialReference per the GSR spec.
        queryResponse!.SpatialReference.Should().NotBeNull();
        queryResponse.SpatialReference!.Wkid.Should().Be(4326);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithSqlFormat_IsAccepted()
    {
        foreach (var sqlFormat in new[] { "standard", "native" })
        {
            var response = await GetWithRetryAsync(
                $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&sqlFormat={sqlFormat}");

            response.Be200Ok();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithUnsupportedFormat_Returns400()
    {
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&f=geojson");

        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var details = jsonDoc.RootElement.GetProperty("error").GetProperty("details")
            .EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty);
        details.Should().Contain(detail => detail.Contains("Output format 'geojson' is not supported"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithNoRelatedFeatures_ReturnsEmptyGroups()
    {
        // Act - Request related records for an object ID that has no related features
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=999&relationshipId={TestRelationshipId}");

        // Assert
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        var queryResponse = JsonSerializer.Deserialize<QueryRelatedRecordsResponse>(
            content, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);

        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().HaveCount(1);
        queryResponse.RelatedRecordGroups[0].ObjectId.Should().Be(999L);
        // Even for a source object with no related rows, relatedRecords must be an empty
        // array rather than null/absent.
        queryResponse.RelatedRecordGroups[0].RelatedRecords.Should().NotBeNull();
        queryResponse.RelatedRecordGroups[0].RelatedRecords.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_EmptyGroupAlwaysEmitsRelatedRecordsArray()
    {
        // The @arcgis/core JS SDK reads group.relatedRecords.length
        // unconditionally and throws "Cannot read properties of undefined (reading
        // 'length')" when the key is absent. Every group (including objectIds with no
        // related rows) must carry relatedRecords as an array. Mix an object with
        // related rows (1) and one without (999) and assert the raw JSON.
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1,999&relationshipId={TestRelationshipId}");

        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var groups = jsonDoc.RootElement.GetProperty("relatedRecordGroups");
        groups.GetArrayLength().Should().Be(2);

        foreach (var group in groups.EnumerateArray())
        {
            group.TryGetProperty("relatedRecords", out var relatedRecords).Should().BeTrue(
                "every group must carry the relatedRecords key so group.relatedRecords.length is safe");
            relatedRecords.ValueKind.Should().Be(JsonValueKind.Array);
        }

        var emptyGroup = groups.EnumerateArray().Single(g => g.GetProperty("objectId").GetInt64() == 999L);
        emptyGroup.GetProperty("relatedRecords").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithTrailingZeroDecimalForeignKey_StampsMatchingOriginOnly()
    {
        await UseMutableFixtureAsync();
        await SeedDecimalForeignKeyRelationshipAsync(relationshipId: 3);
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=812,5&relationshipId=3&outFields=*&returnGeometry=false");
        response.Be200Ok();

        var queryResponse = JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(), FeatureServerJsonContext.Default.QueryRelatedRecordsResponse);
        queryResponse.Should().NotBeNull();
        queryResponse!.RelatedRecordGroups.Should().HaveCount(2);
        RelatedIds(queryResponse, originObjectId: 812L).Should().BeEquivalentTo(new long[] { 9101L, 9102L });
        RelatedIds(queryResponse, originObjectId: 5L).Should().BeEmpty();
    }

    private async Task SeedDecimalForeignKeyRelationshipAsync(int relationshipId)
    {
        var keyField = new MetadataV2Field { Name = "decimal_key", Type = MetadataV2FieldType.Double, Nullable = true };
        _mutableFixture!.UpdateV2ResourceSchemaField(TestLayerId, keyField);
        _mutableFixture.UpdateV2ResourceSchemaField(1, keyField);
        var decimalRelationship = new MetadataV2Relationship
        {
            Id = relationshipId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Name = "Decimal Key Relationship",
            RelatedResourceId = "res-layer-1",
            Role = "esriRelRoleOrigin",
            OriginField = "decimal_key",
            DestinationField = "decimal_key",
            GeoServicesRelationshipId = relationshipId
        };
        await _mutableFixture.UpdateV2ResourceAsync(
            TestLayerId, resource => resource with { Relationships = [.. resource.Relationships, decimalRelationship] });
        await using var connection = await _mutableFixture.Postgres.GetConnectionAsync(_mutableFixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE features SET attributes = attributes || jsonb_build_object('decimal_key', 9.00::numeric(10,2)) WHERE layer_id = 0 AND objectid = 5;
            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (812, 0, ST_SetSRID(ST_MakePoint(-122.4, 37.6), 4326), jsonb_build_object('name', 'Origin 812', 'decimal_key', 5.00::numeric(10,2))),
                (9101, 1, ST_SetSRID(ST_MakePoint(-122.4, 37.6), 4326), jsonb_build_object('name', 'Decimal Child 1', 'decimal_key', 5.00::numeric(10,2))),
                (9102, 1, ST_SetSRID(ST_MakePoint(-122.4, 37.6), 4326), jsonb_build_object('name', 'Decimal Child 2', 'decimal_key', 5.00::numeric(10,2)));
            """;
        await command.ExecuteNonQueryAsync();
    }

    #endregion

    #region Security Tests

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithSqlInjectionAttempt_Returns400()
    {
        // Act - Attempt SQL injection in WHERE clause
        var maliciousWhere = Uri.EscapeDataString("name='test'; DROP TABLE users; --");
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&where={maliciousWhere}");

        // Assert
        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("message").GetString().Should().Be("Bad Request");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("SQL injection attempt detected"));
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithInvalidWhereClause_Returns400()
    {
        // Act - Invalid WHERE clause format
        var invalidWhere = Uri.EscapeDataString("invalid syntax here");
        var response = await GetWithRetryAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords?objectIds=1&relationshipId={TestRelationshipId}&where={invalidWhere}");

        // Assert
        await response.AssertGeoServicesErrorAsync(400);

        var content = await response.Content.ReadAsStringAsync();
        using var jsonDoc = JsonDocument.Parse(content);
        var errorElement = jsonDoc.RootElement.GetProperty("error");
        errorElement.GetProperty("message").GetString().Should().Be("Bad Request");
        errorElement.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString() ?? string.Empty)
            .Should().Contain(detail => detail.Contains("Invalid query parameters"));
    }

    #endregion

    #region HTTP Method Tests

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("PUT /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithWrongHttpMethod_Returns405()
    {
        await UseMutableFixtureAsync();
        // Act
        var response = await _fixture.Client.PutAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords", null);

        // Assert
        await response.AssertGeoServicesErrorAsync(405);
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("DELETE /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WithDeleteMethod_Returns405()
    {
        await UseMutableFixtureAsync();
        // Act
        var response = await _fixture.Client.DeleteAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/queryRelatedRecords");

        // Assert
        await response.AssertGeoServicesErrorAsync(405);
    }

    #endregion
}
