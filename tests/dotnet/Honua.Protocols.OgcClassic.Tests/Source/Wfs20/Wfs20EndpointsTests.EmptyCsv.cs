// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit.Attributes;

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
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&OUTPUTFORMAT=csv");
        fullNonEmpty.Length.Should().BeGreaterThan(1);

        var fullEmpty = await FetchCsvLinesAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&OUTPUTFORMAT=csv&CQL_FILTER=name%3D%27__no_such_row__%27");
        fullEmpty.Should().ContainSingle();
        fullEmpty[0].Should().Be(fullNonEmpty[0]);

        var projectedNonEmpty = await FetchCsvLinesAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&PROPERTYNAME=name&OUTPUTFORMAT=csv");
        projectedNonEmpty.Length.Should().BeGreaterThan(1);

        var projectedEmpty = await FetchCsvLinesAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=test:Test_Layer&PROPERTYNAME=name&OUTPUTFORMAT=csv&CQL_FILTER=name%3D%27__no_such_row__%27");
        projectedEmpty.Should().ContainSingle();
        projectedEmpty[0].Should().Be(projectedNonEmpty[0]);

        var multiQueryEmpty = await PostEmptyMultiQueryCsvLinesAsync();
        multiQueryEmpty.Should().ContainSingle();
        multiQueryEmpty[0].Should().Be(projectedNonEmpty[0]);
    }

    private async Task<string[]> FetchCsvLinesAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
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
