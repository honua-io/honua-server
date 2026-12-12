// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Common;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GmlGeometryIdsTests
{
    [Fact]
    public void Assign_GeometryWrittenWithoutIds_GivesEveryGeometryElementAnId()
    {
        const string markup =
            "<gml:MultiSurface srsName=\"urn:ogc:def:crs:EPSG::4326\"><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>" +
            "<gml:posList>0 0 0 1 1 1 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>" +
            "<gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>2 2 2 3 3 3 2 2</gml:posList>" +
            "</gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>";

        var result = GmlGeometryIds.Assign(markup, "parcels.7-geom");

        result.Should().StartWith("<gml:MultiSurface gml:id=\"parcels.7-geom\" srsName=");
        result.Should().Contain("<gml:Polygon gml:id=\"parcels.7-geom-1\">");
        result.Should().Contain("<gml:Polygon gml:id=\"parcels.7-geom-2\">");
        result.Should().NotContain("<gml:LinearRing gml:id");
    }

    [Fact]
    public void Assign_RepeatedIdOnEveryMember_MakesEachIdUnique()
    {
        const string markup =
            "<gml:MultiPoint gml:id=\"geom.70.9\" srsName=\"EPSG:4326\"><gml:pointMember><gml:Point gml:id=\"geom.70.9\">" +
            "<gml:pos>1 2</gml:pos></gml:Point></gml:pointMember><gml:pointMember><gml:Point gml:id=\"geom.70.9\"/>" +
            "</gml:pointMember></gml:MultiPoint>";

        var result = GmlGeometryIds.Assign(markup, "pts.9-geom");

        result.Should().Be(
            "<gml:MultiPoint gml:id=\"pts.9-geom\" srsName=\"EPSG:4326\"><gml:pointMember><gml:Point gml:id=\"pts.9-geom-1\">" +
            "<gml:pos>1 2</gml:pos></gml:Point></gml:pointMember><gml:pointMember><gml:Point gml:id=\"pts.9-geom-2\"/>" +
            "</gml:pointMember></gml:MultiPoint>");
    }
}
