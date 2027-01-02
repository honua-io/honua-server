// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_CqlFilter_FiltersMatchingAndNonMatchingRowsInPostGis()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "CqlMatchRow");
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "CqlOtherRow");

        var (matchStatus, matchBody) = await GetWfsWithCqlAsync(fixture, "name = 'CqlMatchRow'");
        matchStatus.Should().Be(HttpStatusCode.OK, matchBody);
        XDocument.Parse(matchBody).Root?.Attribute("numberMatched")?.Value.Should().Be("1");
        matchBody.Should().Contain("CqlMatchRow").And.NotContain("CqlOtherRow");

        var (missStatus, missBody) = await GetWfsWithCqlAsync(fixture, "name = 'CqlNoSuchRow'");
        missStatus.Should().Be(HttpStatusCode.OK, missBody);
        XDocument.Parse(missBody).Root?.Attribute("numberMatched")?.Value.Should().Be("0");
        missBody.Should().NotContain("CqlMatchRow").And.NotContain("CqlOtherRow");

        var (badStatus, badBody) = await GetWfsWithCqlAsync(fixture, "BOGUS(name) = 1");
        badStatus.Should().Be(HttpStatusCode.BadRequest, badBody);
        badBody.Should().Contain("InvalidParameterValue")
            .And.Contain("Invalid CQL_FILTER expression.")
            .And.NotContain("BOGUS");
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetWfsWithCqlAsync(
        WebAppFixture fixture,
        string cqlFilter)
    {
        var response = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&CQL_FILTER={Uri.EscapeDataString(cqlFilter)}");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_CqlFilter_FiltersMatchingAndNonMatchingRowsInPostGis()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "CqlMatchRow");
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "CqlOtherRow");

        var (matchStatus, matchBody) = await GetWfsPropertyValueWithCqlAsync(fixture, "name = 'CqlMatchRow'");
        matchStatus.Should().Be(HttpStatusCode.OK, matchBody);
        (XDocument.Parse(matchBody).Root?.Attribute("numberMatched")?.Value).Should().Be("1");
        matchBody.Should().Contain("CqlMatchRow").And.NotContain("CqlOtherRow");

        var (missStatus, missBody) = await GetWfsPropertyValueWithCqlAsync(fixture, "name = 'CqlNoSuchRow'");
        missStatus.Should().Be(HttpStatusCode.OK, missBody);
        (XDocument.Parse(missBody).Root?.Attribute("numberMatched")?.Value).Should().Be("0");
        missBody.Should().NotContain("CqlMatchRow").And.NotContain("CqlOtherRow");

        var (badStatus, badBody) = await GetWfsPropertyValueWithCqlAsync(fixture, "BOGUS(name) = 1");
        badStatus.Should().Be(HttpStatusCode.BadRequest, badBody);
        badBody.Should().Contain("InvalidParameterValue")
            .And.Contain("Invalid CQL_FILTER expression.")
            .And.NotContain("BOGUS");
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetWfsPropertyValueWithCqlAsync(
        WebAppFixture fixture,
        string cqlFilter)
    {
        var response = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=Test_Layer&VALUEREFERENCE=name&CQL_FILTER={Uri.EscapeDataString(cqlFilter)}");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTheory]
    [InlineData("CQL_FILTER=name%3D%27NoSuchRow%27", "cql_filter")]
    [InlineData("VIEWPARAMS=region:oahu", "viewparams")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_TransactionDelete_RowSelectionParameterInUrl_IsRefusedAndKeepsTheRow(
        string queryString,
        string expectedLocator)
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "CqlDeleteTarget");
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="Test_Layer">
                <fes:Filter>
                  <fes:PropertyIsEqualTo>
                    <fes:ValueReference>name</fes:ValueReference>
                    <fes:Literal>CqlDeleteTarget</fes:Literal>
                  </fes:PropertyIsEqualTo>
                </fes:Filter>
              </wfs:Delete>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync($"/wfs?{queryString}", requestContent);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain($"locator=\"{expectedLocator}\"");
        var (_, remaining) = await GetWfsWithCqlAsync(fixture, "name = 'CqlDeleteTarget'");
        remaining.Should().Contain("numberMatched=\"1\"");
    }
}
