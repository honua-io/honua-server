// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesCoreContractTests : IAsyncLifetime
{
    private const int TestLayerId = 0;
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        _fixture.ReplaceService<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions
        {
            Query = new QueryLimits
            {
                MaxOffset = 1,
            },
        }));

        await _fixture.InitializeAsync();
        _fixture.UpdateV2ResourceMetadata(
            TestLayerId,
            spatial: new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.None,
            },
            clearTemporal: true);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_AtMaximumOffset_DoesNotAdvertiseUnreachableNextLink()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items?limit=1&offset=1&sortby=name");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);
        json.RootElement.GetProperty("links").EnumerateArray()
            .Should().NotContain(link => link.GetProperty("rel").GetString() == RelationTypes.Next);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_FollowingNextLinksPastMaximumOffset_ReachesEveryMatchedFeature()
    {
        var seenIds = new List<string>();
        long? numberMatched = null;
        string? nextUrl = $"/ogc/features/collections/{TestLayerId}/items?limit=1";

        for (var page = 0; page < 20 && nextUrl is not null; page++)
        {
            var response = await _fixture.Client.GetAsync(nextUrl);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            numberMatched ??= json.RootElement.GetProperty("numberMatched").GetInt64();
            seenIds.AddRange(json.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetProperty("id").ToString()));
            nextUrl = json.RootElement.GetProperty("links").EnumerateArray()
                .FirstOrDefault(link => link.GetProperty("rel").GetString() == RelationTypes.Next)
                .ValueKind == JsonValueKind.Object
                    ? json.RootElement.GetProperty("links").EnumerateArray()
                        .First(link => link.GetProperty("rel").GetString() == RelationTypes.Next)
                        .GetProperty("href").GetString()
                    : null;
        }

        numberMatched.Should().BeGreaterThan(2);
        nextUrl.Should().BeNull();
        seenIds.Should().OnlyHaveUniqueItems();
        seenIds.Should().HaveCount((int)numberMatched!.Value);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_AtMaximumOffset_SignalsTheOffsetCap()
        => await AssertOffsetCapAsync("json");

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CsvAtMaximumOffset_SignalsTheOffsetCap()
    {
        await AssertOffsetCapAsync("csv");

        using var firstPage = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items?f=csv&limit=1&sortby=name");
        firstPage.StatusCode.Should().Be(HttpStatusCode.OK);
        firstPage.Headers.Contains(OgcFeaturesQueryHandler.OffsetCapHeader).Should().BeFalse();
    }

    private async Task AssertOffsetCapAsync(string format)
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items?f={format}&limit=1&offset=1&sortby=name");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues(OgcFeaturesQueryHandler.OffsetCapHeader, out var values).Should().BeTrue();
        values!.Single().Should().Contain("Limits:Query:MaxOffset=1");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_PastMaximumOffset_ReturnsBadRequestNamingTheCap()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items?limit=1&offset=2");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Limits:Query:MaxOffset");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_WithBboxOnNonSpatialCollection_MatchesAllFeatures()
    {
        var expectedIds = await GetReturnedFeatureIdsAsync(
            $"/ogc/features/collections/{TestLayerId}/items");

        var actualIds = await GetReturnedFeatureIdsAsync(
            $"/ogc/features/collections/{TestLayerId}/items?bbox=0,0,1,1");

        actualIds.Should().Equal(expectedIds);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_WithDatetimeOnNonTemporalCollection_MatchesAllFeatures()
    {
        var expectedIds = await GetReturnedFeatureIdsAsync(
            $"/ogc/features/collections/{TestLayerId}/items");

        var actualIds = await GetReturnedFeatureIdsAsync(
            $"/ogc/features/collections/{TestLayerId}/items?datetime=1900-01-01T00:00:00Z");

        actualIds.Should().Equal(expectedIds);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/api")]
    public async Task GetOpenApiSpec_ItemsParametersMatchRuntimeContract()
    {
        var response = await _fixture.Client.GetAsync("/ogc/features/api");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var parameters = json.RootElement
            .GetProperty("paths")
            .GetProperty("/collections/{collectionId}/items")
            .GetProperty("get")
            .GetProperty("parameters")
            .EnumerateArray()
            .ToDictionary(parameter => parameter.GetProperty("name").GetString()!, StringComparer.Ordinal);

        parameters["limit"].GetProperty("schema").GetProperty("maximum").GetInt32()
            .Should().Be(new LimitsOptions().Query.MaxRecordCount);
        parameters.Keys.Should().Contain(["ids", "properties", "sortby"]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_StreamingGmlCursorAndSortedJsonCap_PreserveHeaderAndOmitNumberMatched()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        var insertedIds = await InsertStreamingTestRowsAsync(connection);
        try
        {
            await AssertStreamingGmlCursorResponseAsync();
            await AssertStreamingJsonCursorAndSortedCapResponsesAsync();
        }
        finally
        {
            await DeleteStreamingTestRowsAsync(connection, insertedIds);
        }
    }

    private static async Task<List<long>> InsertStreamingTestRowsAsync(Npgsql.NpgsqlConnection connection)
    {
        var insertedIds = new List<long>();
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT 0, NULL, jsonb_build_object('name', 'stream-row-' || g)
            FROM generate_series(1, 205) AS g
            RETURNING objectid;
            """;
        await using var reader = await insert.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            insertedIds.Add(reader.GetInt64(0));
        }

        return insertedIds;
    }

    private static async Task DeleteStreamingTestRowsAsync(Npgsql.NpgsqlConnection connection, List<long> insertedIds)
    {
        if (insertedIds.Count == 0)
        {
            return;
        }

        await using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM features WHERE layer_id = 0 AND objectid = ANY(@ids);";
        delete.Parameters.AddWithValue("ids", insertedIds.ToArray());
        await delete.ExecuteNonQueryAsync();
    }

    private async Task AssertStreamingGmlCursorResponseAsync()
    {
        using var gmlResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items?f=gml&limit=201&cursor=1");
        var gmlBody = await gmlResponse.Content.ReadAsStringAsync();
        gmlResponse.StatusCode.Should().Be(HttpStatusCode.OK, gmlBody);
        gmlBody.Should().NotContain("numberMatched=");
        gmlResponse.Headers.TryGetValues("Link", out var gmlLinks).Should().BeTrue();
        gmlLinks!.Should().Contain(link => link.Contains("rel=\"next\"") && link.Contains("cursor="));
    }

    private async Task AssertStreamingJsonCursorAndSortedCapResponsesAsync()
    {
        using var jsonCursorResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items?f=json&limit=201&offset=1");
        jsonCursorResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        jsonCursorResponse.Headers.Contains(OgcFeaturesQueryHandler.OffsetCapHeader).Should().BeFalse();
        using var jsonCursorDoc = JsonDocument.Parse(await jsonCursorResponse.Content.ReadAsStringAsync());
        jsonCursorDoc.RootElement.GetProperty("links").EnumerateArray()
            .Any(link => link.GetProperty("rel").GetString() == "next"
                && link.GetProperty("href").GetString()!.Contains("cursor=", StringComparison.Ordinal))
            .Should().BeTrue();

        using var jsonResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items?f=json&limit=201&offset=1&sortby=name");
        jsonResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        jsonResponse.Headers.TryGetValues(OgcFeaturesQueryHandler.OffsetCapHeader, out var values).Should().BeTrue();
        values!.Single().Should().Contain("Limits:Query:MaxOffset=1");
    }

    private async Task<string[]> GetReturnedFeatureIdsAsync(string requestUri)
    {
        var response = await _fixture.Client.GetAsync(requestUri);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("id").ToString())
            .ToArray();
    }
}
