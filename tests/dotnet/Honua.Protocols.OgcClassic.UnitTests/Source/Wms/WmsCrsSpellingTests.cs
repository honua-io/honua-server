// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Classic.Wms;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.OgcClassic.Wms;

public sealed class WmsCrsSpellingTests
{
    [UnitTheory]
    [InlineData("CRS:84", 4326, "CRS:84")]
    [InlineData("crs84", 4326, "CRS:84")]
    [InlineData("OGC:CRS84", 4326, "CRS:84")]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", 4326, "CRS:84")]
    [InlineData("urn:ogc:def:crs:OGC:2:84", 4326, "CRS:84")]
    [InlineData("urn:x-ogc:def:crs:OGC::CRS84", 4326, "CRS:84")]
    [InlineData("http://www.opengis.net/def/crs/OGC/1.3/CRS84", 4326, "CRS:84")]
    [InlineData("https://www.opengis.net/def/crs/OGC/0/CRS84", 4326, "CRS:84")]
    [InlineData("[CRS:84]", 4326, "CRS:84")]
    [InlineData("EPSG:4326", 4326, "EPSG:4326")]
    [InlineData(" epsg:3857 ", 3857, "EPSG:3857")]
    [InlineData("EPSG:03857", 3857, "EPSG:3857")]
    [InlineData("4326", 4326, "EPSG:4326")]
    [InlineData("urn:ogc:def:crs:EPSG::2154", 2154, "EPSG:2154")]
    [InlineData("urn:ogc:def:crs:EPSG:6.9:2154", 2154, "EPSG:2154")]
    [InlineData("<http://www.opengis.net/def/crs/EPSG/0/2154>", 2154, "EPSG:2154")]
    [InlineData("""{"wkid":102100}""", 102100, "EPSG:102100")]
    [InlineData("""{"wkid":4326}""", 4326, "EPSG:4326")]
    public void TryParseWmsCrs_AcceptsEachSpelling(string crs, int expectedSrid, string expectedName)
    {
        WmsRequestHandlers.TryParseWmsCrs(crs, out var srid, out var name).Should().BeTrue();
        (srid, name).Should().Be((expectedSrid, expectedName));
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("EPSG:0")]
    [InlineData("EPSG:-4326")]
    [InlineData("EPSG:43260000000")]
    [InlineData("CRS:83")]
    [InlineData("OGC:WGS84")]
    [InlineData("urn:ogc:def:crs:EPSG::")]
    [InlineData("[[EPSG:4326]]")]
    [InlineData("http://example.test/def/crs/EPSG/0/4326")]
    public void TryParseWmsCrs_RefusesOtherText(string crs)
        => WmsRequestHandlers.TryParseWmsCrs(crs, out _, out _).Should().BeFalse();
}
