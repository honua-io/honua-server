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
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeatureById_NonNumericQualifiedId_ReturnsInvalidParameterValue()
    {
        const string featureId = "test.Test_Layer.abc";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID={Uri.EscapeDataString(featureId)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeStoredQueries")]
    public async Task Wfs_DescribeStoredQueries_UnknownId_ReturnsInvalidParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DescribeStoredQueries&VERSION=2.0.0&STOREDQUERY_ID=urn:honua:test:no-such-query");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"storedquery_id\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DropStoredQuery")]
    public async Task Wfs_DropStoredQuery_MissingId_ReturnsMissingParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DropStoredQuery&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"MissingParameterValue\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "CreateStoredQuery")]
    public async Task Wfs_CreateStoredQuery_UnsupportedQueryClausesOrMultipleQueries_ReturnsOperationNotSupported()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        (string Xml, string ExpectedLocator)[] cases =
        [
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\"><wfs:PropertyName>name</wfs:PropertyName></wfs:Query>"), "PropertyName"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\"><fes:SortBy><fes:SortProperty><fes:ValueReference>name</fes:ValueReference></fes:SortProperty></fes:SortBy></wfs:Query>"), "SortBy"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" srsName=\"urn:ogc:def:crs:EPSG::3857\" />"), "srsName"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" aliases=\"a\" />"), "aliases"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" featureVersion=\"1\" />"), "featureVersion"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" /><wfs:Query typeNames=\"Related_Test_Layer_1\" />"), "Query"),
            (BuildMultipleQueryExpressionTextXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}"), "QueryExpressionText"),
            (BuildMultipleStoredQueryDefinitionsXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}"), "StoredQueryDefinition")
        ];

        foreach (var (xml, expectedLocator) in cases)
        {
            using var body = new StringContent(xml, Encoding.UTF8, "application/xml");
            using var response = await fixture.Client.PostAsync("/wfs", body);
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
            content.Should().Contain("ExceptionReport");
            content.Should().Contain("exceptionCode=\"OperationNotSupported\"");
            content.Should().Contain($"locator=\"{expectedLocator}\"");
        }
    }

    private static string BuildCreateStoredQueryXml(string storedQueryId, string queryMarkup) => $$"""
        <wfs:CreateStoredQuery service="WFS" version="2.0.0"
            xmlns:wfs="http://www.opengis.net/wfs/2.0"
            xmlns:fes="http://www.opengis.net/fes/2.0">
          <wfs:StoredQueryDefinition id="{{storedQueryId}}">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              {{queryMarkup}}
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
        </wfs:CreateStoredQuery>
        """;

    private static string BuildMultipleQueryExpressionTextXml(string storedQueryId) => $$"""
        <wfs:CreateStoredQuery service="WFS" version="2.0.0"
            xmlns:wfs="http://www.opengis.net/wfs/2.0">
          <wfs:StoredQueryDefinition id="{{storedQueryId}}">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
        </wfs:CreateStoredQuery>
        """;

    private static string BuildMultipleStoredQueryDefinitionsXml(string storedQueryIdPrefix) => $$"""
        <wfs:CreateStoredQuery service="WFS" version="2.0.0"
            xmlns:wfs="http://www.opengis.net/wfs/2.0">
          <wfs:StoredQueryDefinition id="{{storedQueryIdPrefix}}:1">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
          <wfs:StoredQueryDefinition id="{{storedQueryIdPrefix}}:2">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
        </wfs:CreateStoredQuery>
        """;
}
