// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class WfsWmsStorageBoundReadTests
{
    private const string LabelCql = $"label = '{Marker}'";
    private const string LabelFes =
        "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo>" +
        $"<fes:ValueReference>label</fes:ValueReference><fes:Literal>{Marker}</fes:Literal>" +
        "</fes:PropertyIsEqualTo></fes:Filter>";

    [IntegrationTheory]
    [InlineData("CQL_FILTER", LabelCql)]
    [InlineData("FILTER", LabelFes)]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_PublicationAliasFilter_DrawsOnlyMatchingPoint(string parameter, string predicate)
    {
        PublishNameAsLabel();
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{ServiceName}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0" +
            $"&CRS=CRS:84&BBOX=-40,-40,40,40&WIDTH=160&HEIGHT=160&LAYERS={QualifiedLayerName}" +
            $"&STYLES=&FORMAT=image/png&TRANSPARENT=TRUE&{parameter}={Uri.EscapeDataString(predicate)}");
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        bitmap.GetPixel(100, 40).Alpha.Should().BePositive();
        bitmap.GetPixel(60, 120).Alpha.Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_PublicationAliasFilter_ReturnsOnlyMatchingFeature()
    {
        PublishNameAsLabel();
        using var page = JsonDocument.Parse(await ReadAsync(
            $"{ExactFeatureRequest}&OUTPUTFORMAT=application/json&CQL_FILTER={Uri.EscapeDataString(LabelCql)}"));
        var features = page.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(1);
        var properties = features[0].GetProperty("properties");
        properties.GetProperty("label").GetString().Should().Be(Marker);
        properties.TryGetProperty("name", out _).Should().BeFalse();
    }

    private void PublishNameAsLabel()
    {
        var schema = _fixture.CurrentSchema!;
        var graph = BuildSourceTableGraph(schema);
        var publication = graph.Publications.Single() with
        {
            FieldAliases = new Dictionary<string, string> { ["name"] = "label" }
        };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { Publications = [publication] }, schema: schema);
    }
}
