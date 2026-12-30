// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_EmptyCsvMatchesNonEmptyCsvHeader()
    {
        var fullNonEmpty = await FetchCsvLinesAsync(
            _fixture.Client,
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&OUTPUTFORMAT=csv");
        fullNonEmpty.Length.Should().BeGreaterThan(1);

        var fullEmpty = await FetchCsvLinesAsync(
            _fixture.Client,
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&OUTPUTFORMAT=csv&CQL_FILTER=name%3D%27__no_such_row__%27");
        fullEmpty.Should().ContainSingle();
        fullEmpty[0].Should().Be(fullNonEmpty[0]);

        var projectedNonEmpty = await FetchCsvLinesAsync(
            _fixture.Client,
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&PROPERTYNAME=name&OUTPUTFORMAT=csv");
        projectedNonEmpty.Length.Should().BeGreaterThan(1);

        var projectedEmpty = await FetchCsvLinesAsync(
            _fixture.Client,
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&PROPERTYNAME=name&OUTPUTFORMAT=csv&CQL_FILTER=name%3D%27__no_such_row__%27");
        projectedEmpty.Should().ContainSingle();
        projectedEmpty[0].Should().Be(projectedNonEmpty[0]);

        var multiQueryEmpty = await PostEmptyMultiQueryCsvLinesAsync();
        multiQueryEmpty.Should().ContainSingle();
        multiQueryEmpty[0].Should().Be(projectedNonEmpty[0]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_AliasedPublication_EmptyAndNonEmptyCsvHeadersMatch()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var graph = fixture.GetCurrentV2GraphSnapshot().Graph;
        fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>().SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Publications = graph.Publications.Select(candidate => candidate.Metadata.Id == "pub-layer-0"
                ? candidate with { FieldAliases = new Dictionary<string, string> { ["name"] = "label" } }
                : candidate).ToArray()
        }, schema: fixture.CurrentSchema);

        var nonEmpty = await FetchCsvLinesAsync(
            fixture.Client,
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&OUTPUTFORMAT=csv");
        nonEmpty.Length.Should().BeGreaterThan(1);

        var empty = await FetchCsvLinesAsync(
            fixture.Client,
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&OUTPUTFORMAT=csv&CQL_FILTER=label%3D%27__no_such_row__%27");
        empty.Should().ContainSingle();
        empty[0].Should().Be(nonEmpty[0]);
    }

    private static async Task<string[]> FetchCsvLinesAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return SplitNonEmptyLines(content);
    }

    private async Task<string[]> PostEmptyMultiQueryCsvLinesAsync()
    {
        const string xml = """
            <wfs:GetFeature service="WFS" version="2.0.0" outputFormat="csv"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>name</wfs:PropertyName>
                <fes:Filter><fes:PropertyIsEqualTo>
                  <fes:ValueReference>name</fes:ValueReference><fes:Literal>__no_such_row_a__</fes:Literal>
                </fes:PropertyIsEqualTo></fes:Filter>
              </wfs:Query>
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>name</wfs:PropertyName>
                <fes:Filter><fes:PropertyIsEqualTo>
                  <fes:ValueReference>name</fes:ValueReference><fes:Literal>__no_such_row_b__</fes:Literal>
                </fes:PropertyIsEqualTo></fes:Filter>
              </wfs:Query>
            </wfs:GetFeature>
            """;
        using var body = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var response = await _fixture.Client.PostAsync("/wfs", body);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return SplitNonEmptyLines(content);
    }

    private static string[] SplitNonEmptyLines(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
}
