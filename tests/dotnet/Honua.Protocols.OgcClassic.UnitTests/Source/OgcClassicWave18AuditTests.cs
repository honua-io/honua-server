// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wms;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.OgcClassic.UnitTests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OgcClassicWave18AuditTests
{
    [Fact]
    public void CatalogCapabilitiesXml_StripsInvalidXml10ControlChars()
    {
        XNamespace ows = "http://www.opengis.net/ows/1.1";
        var metadata = new MetadataV2ObjectMetadata
        {
            Name = "test",
            Publisher = "Org\u0001Name\u000B\u001F",
            Keywords = ["alpha\u0002beta", "line\tok"],
            ContactPoint = new MetadataV2ContactPoint
            {
                Name = "Jane\u0003Doe",
                Email = "jane\u0004@example.com",
                Phone = "555\u0005-0100",
                Url = "https://example.com/\u0006info",
            },
        };

        var provider = CatalogCapabilitiesXml.Provider(metadata, ows);
        var wmsContact = CatalogCapabilitiesXml.WmsContact(metadata);
        var keywords = CatalogCapabilitiesXml.Keywords(metadata, ows).ToArray();

        provider.ToString().Should().Contain("OrgName").And.Contain("JaneDoe");
        wmsContact!.ToString().Should().Contain("OrgName").And.Contain("555-0100");
        keywords[0].ToString().Should().Contain("alphabeta").And.Contain("line\tok");
    }

    [Fact]
    public void SanitizeBinaryFileName_ReplacesControlQuotesAndSemicolons()
    {
        var sanitized = Wfs20Handler.SanitizeBinaryFileName("layer\r\n\";name\\a/b\x01");

        sanitized.Should().Be("layer____name_a_b_");
    }

    [Theory]
    [InlineData(0.0, 1.0)]
    [InlineData(1e-320, 1.0)]
    [InlineData(double.NaN, 1.0)]
    [InlineData(double.PositiveInfinity, 1.0)]
    public void WmsClick_PixelsTo_NonFiniteOrUnderflowedPixelSize_ReturnsMaxValue(double width, double height)
    {
        var wkb = new WKBWriter().Write(new Point(1, 2));
        var click = new WmsRequestHandlers.WmsClick((0, 0), (width, height));

        click.PixelsTo(wkb).Should().Be(double.MaxValue);
    }
}
