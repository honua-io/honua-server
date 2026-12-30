// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    private static readonly string[] UnsupportedXmlCharsets = ["utf-7", "nonexistent-charset"];
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_Iso88591XmlDeclaration_PreservesLatin1Characters()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string expectedName = "Caf\u00E9 Montr\u00E9al";
        var requestBody = BuildLatin1InsertTransaction(
            """<?xml version="1.0" encoding="ISO-8859-1"?>""", "latin1-insert", expectedName);

        var response = await PostLatin1XmlAsync(fixture.Client, requestBody);
        await AssertInsertedFeatureNameAsync(fixture.Client, response, expectedName);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_InvalidUtf8BytesWithoutEncodingDeclaration_ReturnsBadRequest()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var requestBody = BuildLatin1InsertTransaction(string.Empty, "invalid-utf8", "Caf\u00E9");

        var response = await PostLatin1XmlAsync(fixture.Client, requestBody);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport").And.Contain("InvalidParameterValue");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_Iso88591HttpCharsetWithoutXmlDeclaration_PreservesLatin1Characters()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string expectedName = "Caf\u00E9 Montr\u00E9al";
        var requestBody = BuildLatin1InsertTransaction(string.Empty, "latin1-charset", expectedName);

        var response = await PostRawXmlAsync(
            fixture.Client,
            Encoding.Latin1.GetBytes(requestBody),
            "application/xml; charset=ISO-8859-1");
        await AssertInsertedFeatureNameAsync(fixture.Client, response, expectedName);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_UnsupportedHttpCharset_ReturnsBadRequest()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var requestBody = Encoding.ASCII.GetBytes(BuildLatin1InsertTransaction(string.Empty, "bad-charset", "Cafe"));

        foreach (var charset in UnsupportedXmlCharsets)
        {
            var response = await PostRawXmlAsync(
                fixture.Client,
                requestBody,
                $"application/xml; charset={charset}");
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"charset={charset}: {content}");
            content.Should().Contain("ExceptionReport").And.Contain("InvalidParameterValue");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_BomTakesPrecedenceOverHttpCharset_PreservesCharacters()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string expectedName = "Caf\u00E9 Montr\u00E9al";

        byte[] utf8WithBom =
        [
            .. Encoding.UTF8.GetPreamble(),
            .. Encoding.UTF8.GetBytes(BuildLatin1InsertTransaction(string.Empty, "utf8-bom", expectedName)),
        ];
        var utf8Response = await PostRawXmlAsync(
            fixture.Client, utf8WithBom, "application/xml; charset=ISO-8859-1");
        await AssertInsertedFeatureNameAsync(fixture.Client, utf8Response, expectedName);

        byte[] utf16BeWithBom =
        [
            .. Encoding.BigEndianUnicode.GetPreamble(),
            .. Encoding.BigEndianUnicode.GetBytes(BuildLatin1InsertTransaction(string.Empty, "utf16be-bom", expectedName)),
        ];
        var utf16Response = await PostRawXmlAsync(
            fixture.Client, utf16BeWithBom, "application/xml; charset=utf-16");
        await AssertInsertedFeatureNameAsync(fixture.Client, utf16Response, expectedName);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_DeclaredUsAsciiWithNonAsciiByte_ReturnsBadRequest()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var requestBody = BuildLatin1InsertTransaction(
            """<?xml version="1.0" encoding="US-ASCII"?>""", "ascii-invalid", "Caf\u00E9");

        var response = await PostLatin1XmlAsync(fixture.Client, requestBody);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport").And.Contain("InvalidParameterValue");
    }

    private static async Task AssertInsertedFeatureNameAsync(
        HttpClient client,
        HttpResponseMessage insertResponse,
        string expectedName)
    {
        var content = await insertResponse.Content.ReadAsStringAsync();
        insertResponse.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var resourceIdMatch = Regex.Match(content, "rid=\"(?<rid>test\\.Test_Layer\\.\\d+)\"", RegexOptions.CultureInvariant);
        resourceIdMatch.Success.Should().BeTrue(content);
        var resourceId = resourceIdMatch.Groups["rid"].Value;

        var queryResponse = await client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID={resourceId}");
        var queryContent = await queryResponse.Content.ReadAsStringAsync();
        queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryContent);
        queryContent.Should().Contain(expectedName).And.NotContain("\uFFFD");
    }

    private static Task<HttpResponseMessage> PostLatin1XmlAsync(HttpClient client, string xmlBody)
        => PostRawXmlAsync(client, Encoding.Latin1.GetBytes(xmlBody), "application/xml");

    private static async Task<HttpResponseMessage> PostRawXmlAsync(
        HttpClient client,
        byte[] payload,
        string contentType)
    {
        using var requestContent = new ByteArrayContent(payload);
        requestContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return await client.PostAsync("/wfs", requestContent);
    }

    private static string BuildLatin1InsertTransaction(string xmlDeclaration, string handle, string name)
        => $"""
            {xmlDeclaration}
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert handle="{handle}">
                <test:Test_Layer>
                  <test:name>{name}</test:name>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.123 -122.456</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
            </wfs:Transaction>
            """;
}
