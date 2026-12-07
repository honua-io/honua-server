// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using FluentAssertions;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class GmlOrdinateAxesTests
{
    private const string Gml = "http://www.opengis.net/gml/3.2";
    private const string Fes = "http://www.opengis.net/fes/2.0";

    [UnitTest]
    public void SwapHorizontalAxes_ThreeOrdinatePositionWithoutDimension_KeepsTheHeight()
    {
        var point = new XElement(XName.Get("Point", Gml), new XElement(XName.Get("pos", Gml), "1 2 3"));

        GmlOrdinateAxes.SwapHorizontalAxes(point);

        point.Value.Should().Be("2 1 3");
    }

    [UnitTest]
    public void SwapHorizontalAxes_PosListWithDeclaredDimension_SwapsEachTuple()
    {
        var line = new XElement(
            XName.Get("LineString", Gml),
            new XAttribute("srsDimension", "3"),
            new XElement(XName.Get("posList", Gml), "1 2 3 4 5 6"));

        GmlOrdinateAxes.SwapHorizontalAxes(line);

        line.Value.Should().Be("2 1 3 5 4 6");
    }

    [UnitTest]
    public void TopLevelGeometries_IncludesFesEnvelope()
    {
        var filter = new XElement(
            XName.Get("Filter", Fes),
            new XElement(
                XName.Get("BBOX", Fes),
                new XElement(XName.Get("ValueReference", Fes), "shape"),
                new XElement(
                    XName.Get("Envelope", Fes),
                    new XElement(XName.Get("lowerCorner", Fes), "1 2"),
                    new XElement(XName.Get("upperCorner", Fes), "3 4"))));

        var envelope = GmlOrdinateAxes.TopLevelGeometries(filter).Single();
        GmlOrdinateAxes.SwapHorizontalAxes(envelope);

        envelope.Elements().Select(corner => corner.Value).Should().Equal("2 1", "4 3");
    }
}
