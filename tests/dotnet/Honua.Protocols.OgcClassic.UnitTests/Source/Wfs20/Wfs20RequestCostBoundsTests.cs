// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20RequestCostBoundsTests
{
    [UnitTest]
    public void BindList_LongServiceNamespacePrefix_ThrowsArgumentException()
    {
        var longUri = WfsTypeNameBinding.ServiceNamespaceUriPrefix + new string('a', 1_000);
        var act = () => WfsTypeNameBinding.BindList("a:b", prefix => prefix == "a" ? longUri : null, new WfsTypeNameBudget());

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void BindList_ExceedingMaxTokenCount_ThrowsArgumentException()
    {
        var list = string.Join(' ', Enumerable.Repeat("a:b", 257));
        var act = () => WfsTypeNameBinding.BindList(list, static _ => null, new WfsTypeNameBudget());

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void NormalizeLegacyTransaction_NestedCoordinatesElement_ThrowsNotSupportedException()
    {
        var xml = XElement.Parse(
            """
            <wfs:Transaction version="1.0.0" service="WFS" xmlns:wfs="http://www.opengis.net/wfs" xmlns:ogc="http://www.opengis.net/ogc" xmlns:gml="http://www.opengis.net/gml">
              <wfs:Delete typeName="cities">
                <ogc:Filter><ogc:BBOX><gml:Polygon><gml:outerBoundaryIs><gml:LinearRing>
                  <gml:coordinates><gml:coordinates>0,0 1,1</gml:coordinates></gml:coordinates>
                </gml:LinearRing></gml:outerBoundaryIs></gml:Polygon></ogc:BBOX></ogc:Filter>
              </wfs:Delete>
            </wfs:Transaction>
            """);

        var act = () => Wfs20Handler.NormalizeLegacyTransaction(xml);

        act.Should().Throw<NotSupportedException>();
    }

    [UnitTest]
    public void NormalizeLegacyTransaction_ExceedingMaxCoordinateTuples_ThrowsNotSupportedException()
    {
        var coords = string.Join(' ', Enumerable.Repeat("1,1", 100_001));
        var xml = XElement.Parse(
            $"""
            <wfs:Transaction version="1.0.0" service="WFS" xmlns:wfs="http://www.opengis.net/wfs" xmlns:ogc="http://www.opengis.net/ogc" xmlns:gml="http://www.opengis.net/gml">
              <wfs:Delete typeName="cities">
                <ogc:Filter><ogc:BBOX><gml:Box><gml:coordinates>{coords}</gml:coordinates></gml:Box></ogc:BBOX></ogc:Filter>
              </wfs:Delete>
            </wfs:Transaction>
            """);

        var act = () => Wfs20Handler.NormalizeLegacyTransaction(xml);

        act.Should().Throw<NotSupportedException>();
    }

    [UnitTest]
    public void TryReplacePlaceholdersSinglePass_ExpandedOutputExceedsLimit_ReturnsFalse()
    {
        var template = string.Concat(Enumerable.Repeat("${a}", 200));
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = new string('x', 10_000) };

        var result = Wfs20Handler.TryReplacePlaceholdersSinglePass(template, values);

        result.Should().BeNull();
    }

    [UnitTest]
    public void TryReplacePlaceholdersSinglePass_RepeatedUnclosedOpeners_ReturnsLinearly()
    {
        var template = string.Concat(Enumerable.Repeat("${", 50_000)) + "}";
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "1" };

        var result = Wfs20Handler.TryReplacePlaceholdersSinglePass(template, values);

        result.Should().Be(template);
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task HandleWfsRequest_KvpTypeNameBindingExceedsBounds_ReturnsBadRequestInvalidParameterValue()
    {
        var longNamespace = Uri.EscapeDataString($"xmlns(p,{WfsTypeNameBinding.ServiceNamespaceUriPrefix}{new string('a', 300)})");
        var (prefixStatus, prefixBody) = await DispatchGetAsync(
            $"?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&NAMESPACES={longNamespace}&TYPENAMES=p:cities");

        prefixStatus.Should().Be(StatusCodes.Status400BadRequest, prefixBody);
        prefixBody.Should().Contain("exceptionCode=\"InvalidParameterValue\"");

        var manyTokens = Uri.EscapeDataString(string.Join(",", Enumerable.Repeat("p:cities", 257)));
        var (countStatus, countBody) = await DispatchGetAsync(
            $"?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&NAMESPACES={Uri.EscapeDataString("xmlns(p,http://honua.io/wfs/default)")}&TYPENAMES={manyTokens}");

        countStatus.Should().Be(StatusCodes.Status400BadRequest, countBody);
        countBody.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task HandleWfsRequest_LegacyKvpTypeNameBindingExceedsBounds_ReturnsLegacyBadRequest()
    {
        var longNamespace = Uri.EscapeDataString($"xmlns(p={WfsTypeNameBinding.ServiceNamespaceUriPrefix}{new string('a', 300)})");
        var (status, body) = await DispatchGetAsync(
            $"?SERVICE=WFS&VERSION=1.1.0&REQUEST=GetFeature&NAMESPACE={longNamespace}&TYPENAME=p:cities");

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("http://www.opengis.net/ows");
        body.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("POST /wfs")]
    public async Task HandleWfsRequest_XmlQueryTypeNamesExceedsTokenCap_ReturnsBadRequestInvalidParameterValue()
    {
        var manyTokens = string.Join(' ', Enumerable.Repeat("p:cities", 257));
        var xml = $"""
            <wfs:GetFeature service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:p="http://honua.io/wfs/default">
              <wfs:Query typeNames="{manyTokens}" />
            </wfs:GetFeature>
            """;

        var (status, body) = await DispatchPostXmlAsync(xml);

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [UnitTheory]
    [InlineData(257, 1)]
    [InlineData(80, 250)]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    [Endpoint("POST /wfs")]
    public async Task HandleWfsRequest_XmlTypeNameElementsExceedRequestBudget_ReturnsBadRequestInvalidParameterValue(
        int elementCount, int servicePrefixLength)
    {
        var typeNames = string.Concat(Enumerable.Repeat("<wfs:TypeName>p:cities</wfs:TypeName>", elementCount));

        var (status, body) = await DispatchPostXmlAsync(
            WrapInRequest("DescribeFeatureType", servicePrefixLength, typeNames));

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("exceptionCode=\"InvalidParameterValue\"").And.Contain("exceeds the maximum allowed");
    }

    [UnitTheory]
    [InlineData(257, 1)]
    [InlineData(80, 250)]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("POST /wfs")]
    public async Task HandleWfsRequest_XmlQueriesTogetherExceedRequestBudget_ReturnsBadRequestInvalidParameterValue(
        int queryCount, int servicePrefixLength)
    {
        var queries = string.Concat(Enumerable.Repeat("""<wfs:Query typeNames="p:cities" />""", queryCount));

        var (status, body) = await DispatchPostXmlAsync(WrapInRequest("GetFeature", servicePrefixLength, queries));

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("exceptionCode=\"InvalidParameterValue\"").And.Contain("exceeds the maximum allowed");
    }

    private static string WrapInRequest(string operation, int servicePrefixLength, string content)
        => $"""
            <wfs:{operation} service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:p="{WfsTypeNameBinding.ServiceNamespaceUriPrefix}{new string('a', servicePrefixLength)}">
              {content}
            </wfs:{operation}>
            """;

    private static async Task<(int Status, string Body)> DispatchGetAsync(string queryString)
    {
        await using var services = Wfs20StoredQuerySubstitutionTests.CreateServices(new InMemoryWfsStoredQueryStore());
        var handler = Wfs20StoredQuerySubstitutionTests.CreateHandler(_ => { });
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/wfs";
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();
        return await ExecuteRequestAsync(context, handler);
    }

    private static async Task<(int Status, string Body)> DispatchPostXmlAsync(string xml)
    {
        await using var services = Wfs20StoredQuerySubstitutionTests.CreateServices(new InMemoryWfsStoredQueryStore());
        var handler = Wfs20StoredQuerySubstitutionTests.CreateHandler(_ => { });
        var bytes = Encoding.UTF8.GetBytes(xml);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();
        return await ExecuteRequestAsync(context, handler);
    }

    private static async Task<(int Status, string Body)> ExecuteRequestAsync(DefaultHttpContext context, Wfs20Handler handler)
    {
        var result = await Wfs20DispatcherEndpoint.HandleWfsRequest(
            context,
            handler,
            NullLogger<Wfs20Endpoints.Wfs20EndpointsLog>.Instance);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }
}
