// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wps20;

public sealed partial class Wps20EndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    [Endpoint("GET /wps/conformance/results/{token}")]
    public async Task ConformanceEcho_UnlistedMediaType_IsServedAsOctetStreamAttachment()
    {
        const string rawBody = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='raw' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='text/html'>&lt;div&gt;sample&lt;/div&gt;</wps:Data></wps:Input><wps:Output id='complexOutput' transmission='value'/></wps:Execute>";
        using var rawContent = new StringContent(rawBody, Encoding.UTF8, "application/xml");
        using var rawResponse = await _conformanceFixture.Client.PostAsync("/wps", rawContent);

        rawResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        rawResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        rawResponse.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        rawResponse.Headers.TryGetValues("X-Content-Type-Options", out var rawNoSniff).Should().BeTrue();
        rawNoSniff.Should().Contain("nosniff");

        const string refBody = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='text/html'>&lt;div&gt;sample&lt;/div&gt;</wps:Data></wps:Input><wps:Output id='complexOutput' transmission='reference'/></wps:Execute>";
        using var refContent = new StringContent(refBody, Encoding.UTF8, "application/xml");
        using var refExecResponse = await _conformanceFixture.Client.PostAsync("/wps", refContent);
        var resultXml = await refExecResponse.Content.ReadAsStringAsync();
        refExecResponse.StatusCode.Should().Be(HttpStatusCode.OK, resultXml);
        refExecResponse.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        XNamespace xlink = "http://www.w3.org/1999/xlink";
        var referenceElement = XDocument.Parse(resultXml).Descendants(wps + "Reference").Single();
        referenceElement.Attribute("mimeType")!.Value.Should().Be("application/octet-stream");
        var href = referenceElement.Attribute(xlink + "href")!.Value;

        using var derefResponse = await _conformanceFixture.Client.GetAsync(href);
        derefResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        derefResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        derefResponse.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        derefResponse.Headers.TryGetValues("X-Content-Type-Options", out var refNoSniff).Should().BeTrue();
        refNoSniff.Should().Contain("nosniff");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_AllowedMediaType_IsPreservedWithAttachmentHeaders()
    {
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='raw' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='application/xml'><sample>ok</sample></wps:Data></wps:Input><wps:Output id='complexOutput' transmission='value'/></wps:Execute>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");
        using var response = await _conformanceFixture.Client.PostAsync("/wps", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Headers.TryGetValues("X-Content-Type-Options", out var noSniff).Should().BeTrue();
        noSniff.Should().Contain("nosniff");
    }

    [IntegrationTest]
    [Operation(Operations.JobResults)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetResult")]
    public async Task ConformanceEcho_AsyncDocumentResult_IsServedAsAttachment()
    {
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='async' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='text/xml'><sample>ok</sample></wps:Data></wps:Input><wps:Output id='complexOutput' transmission='value'/></wps:Execute>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");
        using var executeResponse = await _conformanceFixture.Client.PostAsync("/wps", content);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        var statusInfo = XDocument.Parse(await executeResponse.Content.ReadAsStringAsync());
        var jobId = statusInfo.Descendants(wps + "JobID").Single().Value;

        using var response = await _conformanceFixture.Client.GetAsync($"/wps?service=WPS&request=GetResult&version=2.0.0&jobId={jobId}");

        var xml = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        XDocument.Parse(xml).Descendants("sample").Single().Value.Should().Be("ok");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
    }
}
