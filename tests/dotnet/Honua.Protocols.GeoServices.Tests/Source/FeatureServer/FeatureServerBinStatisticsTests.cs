// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerBinStatisticsTests(FeatureServerBinStatisticsFixture fixture)
    : IClassFixture<FeatureServerBinStatisticsFixture>
{
    private const string MinMaxStatistics = """
        [{"statisticType":"min","onStatisticField":"population","outStatisticFieldName":"min_population"},
         {"statisticType":"max","onStatisticField":"population","outStatisticFieldName":"max_population"},
         {"statisticType":"min","onStatisticField":"rating","outStatisticFieldName":"min_rating"},
         {"statisticType":"max","onStatisticField":"rating","outStatisticFieldName":"max_rating"},
         {"statisticType":"min","onStatisticField":"timestamp","outStatisticFieldName":"min_timestamp"},
         {"statisticType":"max","onStatisticField":"timestamp","outStatisticFieldName":"max_timestamp"},
         {"statisticType":"min","onStatisticField":"observed_time","outStatisticFieldName":"min_observed_time"},
         {"statisticType":"max","onStatisticField":"observed_time","outStatisticFieldName":"max_observed_time"},
         {"statisticType":"max","onStatisticField":"POPULATION","outStatisticFieldName":"max_population_other_case"},
         {"statisticType":"max","onStatisticField":"objectid","outStatisticFieldName":"max_objectid"},
         {"statisticType":"max","onStatisticField":"name","outStatisticFieldName":"max_name"}]
        """;

    [IntegrationTest]
    [Operation(Operations.QueryBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryBins")]
    public Task QueryBins_MinAndMax_CompareValuesByFieldType()
        => AssertTypedMinMaxAsync("queryBins", """bin={"classificationBin":{"field":"category"}}""");

    [IntegrationTest]
    [Operation(Operations.QueryBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryBins")]
    public Task QueryBins_DateBinMinAndMax_CompareValuesByFieldType()
        => AssertTypedMinMaxAsync("queryBins", """bin={"dateBin":{"field":"event_date","calendarBin":{"unit":"year"}}}""");

    [IntegrationTest]
    [Operation(Operations.QueryDateBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    public Task QueryDateBins_MinAndMax_CompareValuesByFieldType()
        => AssertTypedMinMaxAsync("queryDateBins", """binField=event_date&bin={"calendarBin":{"unit":"year"}}""");

    private async Task AssertTypedMinMaxAsync(string operation, string binParameters)
    {
        using var response = await fixture.App.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{operation}"
            + $"?{binParameters}&where={Uri.EscapeDataString("category='extremes'")}"
            + $"&outStatistics={Uri.EscapeDataString(MinMaxStatistics)}&f=json");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var features = document.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(1);
        var attributes = features[0].GetProperty("attributes");

        Number("min_population").Should().Be(9);
        Number("max_population").Should().Be(1000000);
        Number("max_population_other_case").Should().Be(1000000);
        Number("min_rating").Should().Be(9.5);
        Number("max_rating").Should().Be(10.5);
        Number("max_objectid").Should().Be(7102);
        attributes.GetProperty("min_timestamp").GetDateTimeOffset()
            .Should().Be(new DateTimeOffset(2023, 5, 1, 0, 0, 0, TimeSpan.Zero));
        attributes.GetProperty("max_timestamp").GetDateTimeOffset()
            .Should().Be(new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero));
        attributes.GetProperty("min_observed_time").GetString().Should().Be("09:30:15");
        attributes.GetProperty("max_observed_time").GetString().Should().Be("12:30:45.25");
        attributes.GetProperty("max_name").GetString().Should().Be("small");

        double? Number(string name)
            => attributes.GetProperty(name) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;
    }
}

public sealed class FeatureServerBinStatisticsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.UpdateV2ResourceSchemaField(
            WebAppFixture.TestLayerId,
            new MetadataV2Field { Name = "observed_time", Type = MetadataV2FieldType.Time, Nullable = true });

        // 1717200000000 is 2024-06-01T00:00:00Z, stored the way an edit that posts epoch milliseconds stores it.
        await App.Postgres.ExecuteAsync(
            """
            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (7101, 0, NULL, '{"name":"small","category":"extremes","population":9,"rating":9.5,"timestamp":"2023-05-01T00:00:00Z","event_date":"2024-03-01T00:00:00Z","observed_time":"09:30:15"}'),
                (7102, 0, NULL, '{"name":"large","category":"extremes","population":1000000,"rating":10.5,"timestamp":1717200000000,"event_date":"2024-04-01T00:00:00Z","observed_time":"12:30:45.25"}');
            """,
            App.CurrentSchema);
    }

    public Task DisposeAsync() => App.DisposeAsync();
}
