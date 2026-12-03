// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling.Sld;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

[Trait("Component", "Admin")]
public sealed class SldScaleRangeTests
{
    private const string ScaledRuleSld = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>parcels</Name><UserStyle><FeatureTypeStyle><Rule>
            <MinScaleDenominator>10000</MinScaleDenominator>
            <MaxScaleDenominator>100000</MaxScaleDenominator>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#336699</CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

    [UnitTheory]
    [InlineData(99_000d)]
    [InlineData(75_000d)]
    [InlineData(10_500d)]
    public void Convert_RuleScaleRange_DrawsInsideTheSldScaleRange(double mapScaleDenominator)
    {
        StyleTranslator.ShouldRenderLayer(ConvertScaledRule(), RenderZoom.FromScaleDenominator(mapScaleDenominator))
            .Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(110_000d)]
    [InlineData(9_000d)]
    public void Convert_RuleScaleRange_HidesOutsideTheSldScaleRange(double mapScaleDenominator)
    {
        StyleTranslator.ShouldRenderLayer(ConvertScaledRule(), RenderZoom.FromScaleDenominator(mapScaleDenominator))
            .Should().BeFalse();
    }

    [UnitTest]
    public void Convert_RuleVisibleAtWorldScale_DrawsBelowZoomZero()
    {
        var worldScaleSld = ScaledRuleSld
            .Replace("<MinScaleDenominator>10000</MinScaleDenominator>", string.Empty, StringComparison.Ordinal)
            .Replace("<MaxScaleDenominator>100000</MaxScaleDenominator>", "<MaxScaleDenominator>400000000</MaxScaleDenominator>", StringComparison.Ordinal);
        var layer = SldToMapLibreConverter.Convert(SldParser.Parse(worldScaleSld)).Layers.First();

        StyleTranslator.ShouldRenderLayer(layer, RenderZoom.FromScaleDenominator(300_000_000d)).Should().BeTrue();
    }

    [UnitTest]
    public void Export_ConvertedRule_KeepsTheScaleRange()
    {
        var exported = XDocument.Parse(MapLibreToSldConverter.Export([ConvertScaledRule()], "parcels").SldXml);

        ReadScale(exported, "MaxScaleDenominator").Should().BeApproximately(100_000d, 500d);
        ReadScale(exported, "MinScaleDenominator").Should().BeApproximately(10_000d, 50d);
    }

    private static MapLibreStyleLayer ConvertScaledRule()
        => SldToMapLibreConverter.Convert(SldParser.Parse(ScaledRuleSld)).Layers.First();

    private static double ReadScale(XDocument document, string elementName)
        => double.Parse(
            document.Descendants().Single(element => element.Name.LocalName == elementName).Value,
            CultureInfo.InvariantCulture);
}
