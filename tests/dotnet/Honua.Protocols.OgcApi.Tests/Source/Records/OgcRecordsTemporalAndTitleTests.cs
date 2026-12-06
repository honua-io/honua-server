// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Records;

[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiRecords)]
public sealed class OgcRecordsTemporalAndTitleTests : IAsyncLifetime
{
    private const string CatalogId = "honua-catalog";
    private const string DistinctTitle = "Bathymetric Soundings Archive";
    private const string DistinctKeyword = "cadastre-zx41";
    private const string DistinctTheme = "hydrography-qv7";
    private static readonly DateTimeOffset RecordUpdatedAt = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly MetadataV2TimeRange DataSpan = new()
    {
        Start = new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero),
        End = new DateTimeOffset(2015, 12, 31, 0, 0, 0, TimeSpan.Zero),
    };

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Metadata = resource.Metadata with
            {
                Title = DistinctTitle,
                UpdatedAt = RecordUpdatedAt,
                Keywords = [DistinctKeyword],
                Themes = [DistinctTheme],
            },
            Temporal = (resource.Temporal ?? new MetadataV2ObjectTemporal()) with { Extent = DataSpan },
        });
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    private static string TimedRecordId => $"layer:pub-layer-{WebAppFixture.TestLayerId}";

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_DatetimeIntervalInsideTheDataSpan_ReturnsIt()
    {
        var ids = await GetRecordIdsAsync(
            "datetime=" + Uri.EscapeDataString("2012-01-01T00:00:00Z/2012-12-31T23:59:59Z") + "&limit=100");

        ids.Should().Contain(TimedRecordId, "a dataset whose data spans the requested interval must be returned");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_DatetimeAtTheMetadataEditTime_ExcludesHistoricalData()
    {
        var ids = await GetRecordIdsAsync(
            "datetime=" + Uri.EscapeDataString("2026-03-01T00:00:00Z/2026-03-31T23:59:59Z") + "&limit=100");

        ids.Should().NotContain(TimedRecordId, "datetime filters on the period the data covers, not on when its metadata changed");
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task GetItem_TimedDataset_CarriesTheDataSpanAsRecordTime()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/records/collections/{CatalogId}/items/{Uri.EscapeDataString(TimedRecordId)}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("time").GetProperty("interval").EnumerateArray().Select(bound => bound.GetString())
            .Should().Equal("2010-01-01T00:00:00Z", "2015-12-31T00:00:00Z");
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task GetItem_ServiceWhoseDatasetHidesItsTimeField_DoesNotPublishThatSpan()
    {
        _fixture.MutateV2Graph(graph => graph with
        {
            Resources = [.. graph.Resources.Select(resource => resource with
            {
                Temporal = (resource.Temporal ?? new MetadataV2ObjectTemporal()) with { Extent = DataSpan },
            })],
        });
        (await GetRecordTimeAsync("service:test")).Should().Equal("2010-01-01T00:00:00Z", "2015-12-31T00:00:00Z");

        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            SchemaFields = [.. resource.SchemaFields,
                new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Hidden = true }],
            Temporal = resource.Temporal! with { StartTimeField = "observed_at" },
        });

        (await GetRecordTimeAsync(TimedRecordId)).Should().BeNull();
        (await GetRecordTimeAsync("service:test")).Should().BeNull(
            "a span read from a hidden field is withdrawn from the service record as from the dataset record");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_DatetimeIntervalBeforeTheRecord_ExcludesIt()
    {
        var ids = await GetRecordIdsAsync(
            "datetime=" + Uri.EscapeDataString("2000-01-01T00:00:00Z/2000-12-31T23:59:59Z") + "&limit=100");

        ids.Should().NotContain(TimedRecordId, "a dataset whose data span lies outside the interval must be excluded");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_DatetimeIntervalAfterTheRecord_ExcludesIt()
    {
        var ids = await GetRecordIdsAsync(
            "datetime=" + Uri.EscapeDataString("2030-01-01T00:00:00Z/2030-12-31T23:59:59Z") + "&limit=100");

        ids.Should().NotContain(TimedRecordId);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_OpenEndedDatetime_BoundsTheRecordOnOneSideOnly()
    {
        (await GetRecordIdsAsync("datetime=" + Uri.EscapeDataString("2015-06-01T00:00:00Z/..") + "&limit=100"))
            .Should().Contain(TimedRecordId, "the data span reaches past the lower bound");
        (await GetRecordIdsAsync("datetime=" + Uri.EscapeDataString("2016-01-01T00:00:00Z/..") + "&limit=100"))
            .Should().NotContain(TimedRecordId, "the data span ends before that lower bound");
        (await GetRecordIdsAsync("datetime=" + Uri.EscapeDataString("../2009-12-31T00:00:00Z") + "&limit=100"))
            .Should().NotContain(TimedRecordId, "the data span starts after that upper bound");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_Datetime_StillKeepsRecordsThatHaveNoTemporalValue()
    {
        // Records without a temporal value are kept, asserted against a fixture where OTHER
        // records do have a timestamp — so "kept" is a real decision rather than the only
        // possible outcome.
        var ids = await GetRecordIdsAsync(
            "datetime=" + Uri.EscapeDataString("2020-01-01T00:00:00Z/2020-12-31T23:59:59Z") + "&limit=100");

        ids.Should().Contain(
            "service:test",
            "a record with no temporal value carries no instant to test, so datetime must not drop it");
        ids.Should().NotContain(TimedRecordId, "while the timed record in the same response is excluded");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_QMatchesTheRecordTitle()
    {
        // The shipped coverage document states q searches over id, title and description. The
        // haystack omitted the title, and the fixture could not detect it because every seeded
        // title was null.
        var ids = await GetRecordIdsAsync("q=Bathymetric&limit=100");

        ids.Should().Contain(TimedRecordId, "q must match a term that appears only in the title");
        ids.Should().NotContain("service:test", "and must not match records whose text lacks the term");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task GetItem_ReturnsTheDistinctTitleRatherThanTheName()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/records/collections/{CatalogId}/items/{Uri.EscapeDataString(TimedRecordId)}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("properties").GetProperty("title").GetString().Should().Be(
            DistinctTitle,
            "the record title must come from the catalog title, not collapse to the machine name");
    }

    [IntegrationTheory]
    [InlineData(DistinctKeyword)]
    [InlineData(DistinctTheme)]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_QMatchesAKeywordOrThemeFoundNowhereElse(string term)
    {
        var ids = await GetRecordIdsAsync($"q={Uri.EscapeDataString(term)}&limit=100");

        ids.Should().Contain(TimedRecordId, "q searches the record's keywords and themes, as the catalog search does");
        ids.Should().NotContain("service:test");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task GetItems_QMatchesThePrefixedRecordId()
    {
        // The coverage document says q searches the record id. The haystack carried only the bare
        // layer id / service name, so a term equal to the record's actual id found nothing.
        var ids = await GetRecordIdsAsync($"q={Uri.EscapeDataString(TimedRecordId)}&limit=100");

        ids.Should().Contain(
            TimedRecordId,
            "a term equal to the record's own id must return that record");
        ids.Should().NotContain("service:test", "and must not return records with a different id");
    }

    private async Task<string?[]?> GetRecordTimeAsync(string recordId)
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/records/collections/{CatalogId}/items/{Uri.EscapeDataString(recordId)}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var json = JsonDocument.Parse(content);
        var time = json.RootElement.GetProperty("time");
        return time.ValueKind == JsonValueKind.Null
            ? null
            : [.. time.GetProperty("interval").EnumerateArray().Select(bound => bound.GetString())];
    }

    private async Task<string[]> GetRecordIdsAsync(string query)
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/records/collections/{CatalogId}/items?{query}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var json = JsonDocument.Parse(content);
        return [.. json.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("id").GetString()!)];
    }
}
