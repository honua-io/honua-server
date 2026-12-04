// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.Tests.ParquetUnitSupport;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string ControlCharacterName = "Bad\u0001Value";
    private const string ReplacedControlCharacterName = "Bad\uFFFDValue";

    [IntegrationTheory]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    [InlineData("id")]
    [InlineData("gid")]
    [InlineData("fid")]
    [InlineData("objectid")]
    public async Task Export_GeoParquetOfSourceBackedLayer_AnyKeyColumnName_WritesEveryRowWithOneObjectIdColumn(string keyColumn)
    {
        await UseServerFeatureStoreConnectionAsync();
        var rename = keyColumn == "id" ? string.Empty : $"ALTER TABLE public.{_tableName} RENAME COLUMN id TO {keyColumn};";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            {rename}
            INSERT INTO public.{_tableName} (name, population, geom) VALUES ('Second', 200, ST_SetSRID(ST_Point(2, 2), 4326));
            """);
        await PublishDirtyLayerAsync(new([keyColumn, "name", "population"]) { PrimaryKey = keyColumn });

        using var response = await _client.GetAsync(
            $"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/export?format=geoparquet");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        using var reader = ArrowParquetTestReader.Open(bytes);
        reader.ParquetReader.FileMetaData.NumRows.Should().Be(2);
        reader.Schema.FieldsList.Count(field => field.Name.Equals("objectid", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1);
    }

    public static TheoryData<StatisticsCase> NonFiniteStatisticsCases()
    {
        var cases = new TheoryData<StatisticsCase>();
        foreach (var storageMode in new[] { "source", "managed" })
        {
            cases.Add(new StatisticsCase("reading", storageMode, new(2, 4.0, 1.5, 2.5)));
            cases.Add(new StatisticsCase("amount", storageMode, new(3, 1e40, 2.0, 1e40)));
            cases.Add(new StatisticsCase("price", storageMode, new(2, 0.3, 0.1, 0.2)));
        }

        return cases;
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.FeatureServer)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [MemberData(nameof(NonFiniteStatisticsCases))]
    public async Task Statistics_NaNOrHugeOrExactNumeric_ReturnDefinedFiguresWithNaNLeftOut(StatisticsCase statisticsCase)
    {
        await PublishStatisticsLayerAsync(statisticsCase.StorageMode);

        var figures = await ReadFeatureServerStatisticsAsync(statisticsCase.Field, groupBy: null);

        var row = figures.Should().ContainSingle().Subject;
        var expected = statisticsCase.Expected;
        row.GetProperty("n").GetInt64().Should().Be(expected.Count);
        row.GetProperty("total").GetDouble().Should().Be(expected.Sum);
        row.GetProperty("low").GetDouble().Should().Be(expected.Min);
        row.GetProperty("high").GetDouble().Should().Be(expected.Max);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.FeatureServer)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GroupedStatistics_GroupHoldingOnlyNaN_ReportsNoValues()
    {
        await PublishStatisticsLayerAsync();

        var figures = await ReadFeatureServerStatisticsAsync("reading", groupBy: "name");

        figures.Should().HaveCount(3);
        var nanOnly = figures.Single(row => row.GetProperty("name").GetString() == "Second");
        nanOnly.GetProperty("n").GetInt64().Should().Be(0);
        nanOnly.GetProperty("total").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_NaNOrHugeNumeric_ReturnsEveryFigure()
    {
        await PublishStatisticsLayerAsync();
        const string request = """
            {"figures":{
              "readingSum":{"kind":"sum","field":"reading"},
              "readingMean":{"kind":"mean","field":"reading"},
              "amountMax":{"kind":"max","field":"amount"},
              "amountSum":{"kind":"sum","field":"amount"}
            }}
            """;

        using var content = new StringContent(request, Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync($"/ogc/features/collections/{_layerId}/aggregate", content);
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var figures = document.RootElement.GetProperty("figures");
        foreach (var name in new[] { "readingSum", "readingMean", "amountMax", "amountSum" })
        {
            figures.GetProperty(name).GetProperty("status").GetString().Should().Be("ok", payload);
        }

        figures.GetProperty("readingSum").GetProperty("value").GetDouble().Should().Be(4.0);
        figures.GetProperty("readingMean").GetProperty("value").GetDouble().Should().Be(2.0);
        figures.GetProperty("amountMax").GetProperty("value").GetDouble().Should().BeApproximately(1e40, 1e31);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.ODataV4)]
    [Endpoint("GET /odata/Features({layerId})")]
    public async Task ODataApply_NaNOrHugeNumeric_ReturnsDefinedAggregates()
    {
        await PublishStatisticsLayerAsync();

        using var response = await _client.GetAsync(
            $"/odata/Features({_layerId})/$apply?$apply={Uri.EscapeDataString("aggregate(reading with sum as readingSum, amount with max as amountMax)")}");
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var row = document.RootElement.GetProperty("value").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("readingSum").GetDouble().Should().Be(4.0);
        row.GetProperty("amountMax").GetDouble().Should().BeApproximately(1e40, 1e31);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task OgcGml_TextWithControlCharacter_IsWellFormedWithTheCharacterReplaced()
    {
        await PublishControlCharacterLayerAsync();

        using var response = await _client.GetAsync($"/ogc/features/collections/{_layerId}/items?f=gml&limit=10");
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        AssertXmlCarriesReplacedName(XDocument.Parse(payload));
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Wfs20, TestProtocols.Wfs11, TestProtocols.Wfs10)]
    [Endpoint("GET /wfs")]
    [InlineData("2.0.0", "TYPENAMES")]
    [InlineData("1.1.0", "TYPENAME")]
    [InlineData("1.0.0", "TYPENAME")]
    public async Task WfsGml_TextWithControlCharacter_IsWellFormedWithTheCharacterReplaced(string version, string typeNameParameter)
    {
        await PublishControlCharacterLayerAsync();
        var typeName = await GetAdvertisedWfsTypeNameAsync(_layerId!.Value);

        using var response = await _client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION={version}&{typeNameParameter}={Uri.EscapeDataString(typeName)}&MAXFEATURES=10");
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        AssertXmlCarriesReplacedName(XDocument.Parse(payload));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task GenerateKml_TextWithControlCharacter_IsWellFormedWithTheCharacterReplaced()
    {
        await PublishControlCharacterLayerAsync();

        using var response = await _client.GetAsync(
            $"/rest/services/{_serviceName}/MapServer/generateKml?docName=dirty&layers={_layerIndex}&f=kml");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().NotContain("json");
        AssertXmlCarriesReplacedName(XDocument.Parse(KmlText(bytes)));
    }

    private async Task PublishStatisticsLayerAsync(string storageMode = "source")
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName}
              ADD COLUMN reading double precision, ADD COLUMN amount numeric, ADD COLUMN price numeric(38,10);
            UPDATE public.{_tableName} SET reading = 1.5, amount = 2, price = 0.1;
            INSERT INTO public.{_tableName} (name, population, geom, reading, amount, price) VALUES
              ('Second', 200, ST_SetSRID(ST_Point(2, 2), 4326), 'NaN', 1e40, 'NaN'),
              ('Third', 300, ST_SetSRID(ST_Point(3, 3), 4326), 2.5, 3, 0.2);
            """);
        await PublishDirtyLayerAsync(new(["id", "name", "population", "reading", "amount", "price"]) { StorageMode = storageMode });
    }

    private async Task PublishControlCharacterLayerAsync()
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"UPDATE public.{_tableName} SET name = 'Bad' || chr(1) || 'Value';");
        await PublishDirtyLayerAsync(new(_idNamePopulationFields) { StorageMode = "managed" });
    }

    private async Task PublishDirtyLayerAsync(DirtyLayer layer)
    {
        var hasGeometry = layer.GeometryColumn is not null;
        var published = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            GeometryColumn = layer.GeometryColumn,
            GeometryType = hasGeometry ? "Point" : null,
            Srid = hasGeometry ? 4326 : null,
            PrimaryKey = layer.PrimaryKey,
            Fields = layer.Fields,
            ServiceName = _serviceName,
            Enabled = true,
            StorageMode = layer.StorageMode
        });
        TrackPublishedLayer(published);
    }

    private async Task<List<JsonElement>> ReadFeatureServerStatisticsAsync(string field, string? groupBy)
    {
        var statistics = JsonSerializer.Serialize(new[]
        {
            new { statisticType = "count", onStatisticField = field, outStatisticFieldName = "n" },
            new { statisticType = "sum", onStatisticField = field, outStatisticFieldName = "total" },
            new { statisticType = "min", onStatisticField = field, outStatisticFieldName = "low" },
            new { statisticType = "max", onStatisticField = field, outStatisticFieldName = "high" },
            new { statisticType = "avg", onStatisticField = field, outStatisticFieldName = "mean" }
        });
        var grouping = groupBy is null ? string.Empty : $"&groupByFieldsForStatistics={groupBy}";
        using var response = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1{grouping}&outStatistics={Uri.EscapeDataString(statistics)}");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(payload);
        return document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").Clone())
            .ToList();
    }

    private static void AssertXmlCarriesReplacedName(XDocument document)
    {
        var texts = document.Descendants().Where(element => !element.HasElements).Select(element => element.Value).ToList();
        texts.Should().Contain(ReplacedControlCharacterName);
        texts.Should().NotContain(text => text.Contains(ControlCharacterName, StringComparison.Ordinal));
    }

    private static string KmlText(byte[] bytes)
    {
        if (bytes is not [(byte)'P', (byte)'K', ..])
        {
            return Encoding.UTF8.GetString(bytes);
        }

        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entry = archive.Entries.First(candidate => candidate.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase));
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public sealed record StatisticsCase(string Field, string StorageMode, StatisticsFigures Expected);

    public sealed record StatisticsFigures(long Count, double Sum, double Min, double Max);

    private sealed record DirtyLayer(string[] Fields)
    {
        public string PrimaryKey { get; init; } = "id";

        public string? StorageMode { get; init; }

        public string? GeometryColumn { get; init; } = "geom";
    }
}
