// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Hosting.UnitTests.Source.Features.Models;

public sealed class OwsExceptionReportTests
{
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    [UnitTest]
    public void Build_Wfs20Envelope_IncludesLanguageAndLocator()
    {
        var xml = OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows11ForWfs20,
            new OwsExceptionPayload("InvalidParameterValue", "Bad <value> & \"quote\"")
            {
                Locator = "typeNames"
            });

        var doc = XDocument.Parse(xml);
        XNamespace ows = "http://www.opengis.net/ows/1.1";
        doc.Root!.Name.Should().Be(ows + "ExceptionReport");
        doc.Root.Attribute("version")!.Value.Should().Be("2.0.0");
        doc.Root.Attribute("language")!.Value.Should().Be("en");
        doc.Root.Attribute(Xsi + "schemaLocation").Should().BeNull();
        var ex = doc.Root.Element(ows + "Exception")!;
        ex.Attribute("exceptionCode")!.Value.Should().Be("InvalidParameterValue");
        ex.Attribute("locator")!.Value.Should().Be("typeNames");
        ex.Elements(ows + "ExceptionText").Select(e => e.Value).Should().Equal("Bad <value> & \"quote\"");
    }

    [UnitTest]
    public void Build_Wcs20WithSchemaAndAdditionalTexts_EmitsSchemaAndAllTexts()
    {
        var xml = OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows20WithSchema,
            new OwsExceptionPayload("NoApplicableCode", "Primary failure")
            {
                AdditionalTexts = ["code: missing_store", "detail: \u0007control"]
            });

        var doc = XDocument.Parse(xml);
        XNamespace ows = "http://www.opengis.net/ows/2.0";
        doc.Root!.Name.Should().Be(ows + "ExceptionReport");
        doc.Root.Attribute("version")!.Value.Should().Be("2.0.0");
        doc.Root.Attribute(Xsi + "schemaLocation")!.Value.Should().Contain("ows/2.0/owsExceptionReport.xsd");
        var ex = doc.Root.Element(ows + "Exception")!;
        ex.Attribute("locator").Should().BeNull();
        ex.Elements(ows + "ExceptionText").Select(e => e.Value)
            .Should().Equal("Primary failure", "code: missing_store", "detail: \uFFFDcontrol");
    }

    [UnitTest]
    public void Build_WmtsEnvelope_MatchesOws11Version100()
    {
        var xml = OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows11WithSchema,
            new OwsExceptionPayload("InvalidParameterValue", "Invalid tile")
            {
                Locator = "TileRow"
            });

        var doc = XDocument.Parse(xml);
        XNamespace ows = "http://www.opengis.net/ows/1.1";
        doc.Root!.Attribute("version")!.Value.Should().Be("1.0.0");
        doc.Root.Attribute(Xsi + "schemaLocation")!.Value.Should().Contain("ows/1.1.0/owsExceptionReport.xsd");
        doc.Root.Element(ows + "Exception")!.Attribute("locator")!.Value.Should().Be("TileRow");
    }

    [UnitTest]
    public void Build_Wfs11WithSchema_MatchesOws10Version100()
    {
        var xml = OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows10WithSchema,
            new OwsExceptionPayload("InvalidParameterValue", "Bad <filter> & \"quote\"")
            {
                Locator = "filter"
            });

        var doc = XDocument.Parse(xml);
        XNamespace ows = "http://www.opengis.net/ows";
        doc.Root!.Name.Should().Be(ows + "ExceptionReport");
        doc.Root.Attribute("version")!.Value.Should().Be("1.0.0");
        doc.Root.Attribute(Xsi + "schemaLocation")!.Value
            .Should().Be("http://www.opengis.net/ows http://schemas.opengis.net/ows/1.0.0/owsExceptionReport.xsd");
        var ex = doc.Root.Element(ows + "Exception")!;
        ex.Attribute("exceptionCode")!.Value.Should().Be("InvalidParameterValue");
        ex.Attribute("locator")!.Value.Should().Be("filter");
        ex.Element(ows + "ExceptionText")!.Value.Should().Be("Bad <filter> & \"quote\"");
    }

    [UnitTest]
    public async Task CreateXmlResult_SetsApplicationXmlAndStatusCode()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();

        var result = OwsExceptionReport.CreateXmlResult(
            OwsExceptionEnvelope.Ows10ForWfs11,
            new OwsExceptionPayload("MissingParameterValue", "Missing REQUEST"),
            StatusCodes.Status400BadRequest);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.ContentType.Should().Be("application/xml; charset=utf-8");
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        var doc = XDocument.Parse(body);
        XNamespace ows = "http://www.opengis.net/ows";
        doc.Root!.Name.Should().Be(ows + "ExceptionReport");
        doc.Root.Attribute("version")!.Value.Should().Be("1.1.0");
    }

    [UnitTest]
    public void Build_Wcs20LocatorWithControlWhitespace_PreservesParsedAttributeValue()
    {
        var xml = OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows20WithSchema,
            new OwsExceptionPayload("InvalidParameterValue", "Bad param")
            {
                Locator = "param\tline1\nline2\rline3"
            });

        var doc = XDocument.Parse(xml);
        XNamespace ows = "http://www.opengis.net/ows/2.0";
        doc.Root!.Element(ows + "Exception")!.Attribute("locator")!.Value
            .Should().Be("param\tline1\nline2\rline3");
    }

    [UnitTest]
    public void Build_LocatorModes_MatchCallerContracts()
    {
        XNamespace ows20 = "http://www.opengis.net/ows/2.0";
        XNamespace ows11 = "http://www.opengis.net/ows/1.1";

        var wpsEmpty = XDocument.Parse(OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows20,
            new OwsExceptionPayload("InvalidParameterValue", "Empty locator") { Locator = "" }));
        wpsEmpty.Root!.Element(ows20 + "Exception")!.Attribute("locator")!.Value.Should().Be("");

        var wpsNull = XDocument.Parse(OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows20,
            new OwsExceptionPayload("InvalidParameterValue", "Null locator")));
        wpsNull.Root!.Element(ows20 + "Exception")!.Attribute("locator").Should().BeNull();

        var wmtsNull = XDocument.Parse(OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows11,
            new OwsExceptionPayload("InvalidParameterValue", "Null locator")));
        wmtsNull.Root!.Element(ows11 + "Exception")!.Attribute("locator")!.Value.Should().Be("");

        var wcsWhitespace = XDocument.Parse(OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows20WithSchema,
            new OwsExceptionPayload("InvalidParameterValue", "Whitespace locator") { Locator = "   " }));
        wcsWhitespace.Root!.Element(ows20 + "Exception")!.Attribute("locator").Should().BeNull();
    }
}
