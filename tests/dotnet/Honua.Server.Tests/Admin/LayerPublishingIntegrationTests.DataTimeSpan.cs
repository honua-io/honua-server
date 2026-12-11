// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private static readonly DateTimeOffset FirstObservation = new(2010, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LastObservation = new(2015, 11, 30, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LaterObservation = new(2018, 6, 15, 0, 0, 0, TimeSpan.Zero);

    private async Task PublishObservedLayerAsync()
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName} ADD COLUMN observed_at timestamptz;
            UPDATE public.{_tableName} SET observed_at = '{FirstObservation:O}';
            INSERT INTO public.{_tableName} (name, population, observed_at, geom)
            VALUES ('Later Feature', 200, '{LastObservation:O}', ST_SetSRID(ST_Point(2, 2), 4326));
            """);

        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = _tableName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            TemporalColumn = "observed_at",
            Fields = [],
            ServiceName = _serviceName
        }));
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.OgcApiRecords)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/extents/refresh")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task PublishWithTemporalColumn_RecordsIsoAndDcatCarryTheDataTimeSpan()
    {
        await PublishObservedLayerAsync();

        PublishedTimeSpan().Should().BeEquivalentTo(new MetadataV2TimeRange { Start = FirstObservation, End = LastObservation });
        var recordId = PublishedRecordId();
        (await RecordIdsAsync("2012-01-01T00:00:00Z/2013-01-01T00:00:00Z")).Should().Contain(recordId,
            "the data covers 2010 to 2015, so an interval inside that span selects the dataset");
        (await RecordIdsAsync("2020-01-01T00:00:00Z/2021-01-01T00:00:00Z")).Should().NotContain(recordId,
            "publishing in the present must not place historical data in the present");
        await AssertRecordTimeSpanAsync(recordId, FirstObservation, LastObservation);

        await InsertObservationAsync(LaterObservation);
        using var refreshed = await _client.PostAsync(
            $"/api/v1/admin/connections/{_connectionId}/layers/extents/refresh?serviceName={_serviceName}", content: null);
        refreshed.StatusCode.Should().Be(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync());

        PublishedTimeSpan().Should().BeEquivalentTo(new MetadataV2TimeRange { Start = FirstObservation, End = LaterObservation });
        await AssertRecordTimeSpanAsync(recordId, FirstObservation, LaterObservation);
    }

    private MetadataV2TimeRange? PublishedTimeSpan()
        => _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[_layerId!.Value].Temporal?.Extent;

    private string PublishedRecordId()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var resourceId = snapshot.Index.ResourcesByStorageLayerId[_layerId!.Value].Metadata.Id;
        return "layer:" + snapshot.Graph.Publications.Single(publication => publication.ResourceId == resourceId && publication.IsPrimary).Metadata.Id;
    }

    private async Task InsertObservationAsync(DateTimeOffset observedAt)
        => await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            INSERT INTO public.{_tableName} (name, population, observed_at, geom)
            VALUES ('Latest Feature', 300, '{observedAt:O}', ST_SetSRID(ST_Point(3, 3), 4326));
            """);

    private async Task<string[]> RecordIdsAsync(string interval)
    {
        using var response = await _client.GetAsync(
            $"/ogc/records/collections/honua-catalog/items?limit=1000&datetime={Uri.EscapeDataString(interval)}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        return [.. json.RootElement.GetProperty("features").EnumerateArray().Select(feature => feature.GetProperty("id").GetString()!)];
    }

    private async Task AssertRecordTimeSpanAsync(string recordId, DateTimeOffset start, DateTimeOffset end)
    {
        var path = $"/ogc/records/collections/honua-catalog/items/{Uri.EscapeDataString(recordId)}";
        using (var record = JsonDocument.Parse(await _client.GetStringAsync(path)))
        {
            record.RootElement.GetProperty("time").GetProperty("interval").EnumerateArray()
                .Select(bound => DateTimeOffset.Parse(bound.GetString()!, System.Globalization.CultureInfo.InvariantCulture))
                .Should().Equal(start, end);
        }

        using (var dcat = JsonDocument.Parse(await _client.GetStringAsync($"{path}?f=dcat")))
        {
            var period = dcat.RootElement.GetProperty("dct:temporal");
            DateTimeOffset.Parse(period.GetProperty("dcat:startDate").GetProperty("@value").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                .Should().Be(start);
            DateTimeOffset.Parse(period.GetProperty("dcat:endDate").GetProperty("@value").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                .Should().Be(end);
        }

        var iso = XDocument.Parse(await _client.GetStringAsync($"{path}?f=iso19139"));
        iso.Descendants().Single(element => element.Name.LocalName == "beginPosition").Value
            .Should().Be(start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
        iso.Descendants().Single(element => element.Name.LocalName == "endPosition").Value
            .Should().Be(end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
    }
}
