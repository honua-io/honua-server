// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.Query)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task AppendImport_DecimalsIntoPublishedWholeNumberField_WidensFieldAndKeepsStatistics()
    {
        const string wholeNumbers = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"name":"base-1","pop":1}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"name":"base-2","pop":2}}]}
            """;
        const string decimals = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[2,2]},"properties":{"name":"fraction","pop":1.5}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,3]},"properties":{"name":"plain","pop":7}}]}
            """;
        var tableName = await ImportAndPublishAttributesAsync(wholeNumbers, ["id", "name", "pop"]);

        var appended = await UploadImportAsync(tableName, decimals, "next.geojson");

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        using var metadata = await GetGeometryJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        metadata.RootElement.GetProperty("fields").EnumerateArray()
            .Single(field => field.GetProperty("name").GetString() == "pop")
            .GetProperty("type").GetString().Should().Be("esriFieldTypeDouble");
        var statistics = Uri.EscapeDataString(
            """[{"statisticType":"sum","onStatisticField":"pop","outStatisticFieldName":"total"},{"statisticType":"count","onStatisticField":"pop","outStatisticFieldName":"n"}]""");
        using var summary = JsonDocument.Parse(await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1&outStatistics={statistics}"));
        var totals = summary.RootElement.GetProperty("features")[0].GetProperty("attributes");
        totals.GetProperty("total").GetDouble().Should().Be(11.5);
        totals.GetProperty("n").GetInt32().Should().Be(4);
    }
}
