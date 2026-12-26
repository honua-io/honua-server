// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using FluentAssertions;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20RequestCostBoundsTests
{
    [UnitTest]
    public void BindList_LongServiceNamespacePrefix_ThrowsArgumentException()
    {
        var longUri = WfsTypeNameBinding.ServiceNamespaceUriPrefix + new string('a', 1_000);
        var act = () => WfsTypeNameBinding.BindList("a:b", prefix => prefix == "a" ? longUri : null);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void BindList_ExceedingMaxTokenCount_ThrowsArgumentException()
    {
        var list = string.Join(' ', Enumerable.Repeat("a:b", 257));
        var act = () => WfsTypeNameBinding.BindList(list, static _ => null);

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

        var ok = Wfs20Handler.TryReplacePlaceholdersSinglePass(template, values, out var result);

        ok.Should().BeFalse();
        result.Should().BeEmpty();
    }

    [UnitTest]
    public void TryReplacePlaceholdersSinglePass_RepeatedUnclosedOpeners_ReturnsLinearly()
    {
        var template = string.Concat(Enumerable.Repeat("${", 50_000)) + "}";
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "1" };

        var ok = Wfs20Handler.TryReplacePlaceholdersSinglePass(template, values, out var result);

        ok.Should().BeTrue();
        result.Should().Be(template);
    }
}
