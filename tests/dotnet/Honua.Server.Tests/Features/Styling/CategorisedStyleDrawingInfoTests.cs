// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Styling;
using Honua.Server.Features.Styling.Sld;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Component", "Styling")]
public sealed class CategorisedStyleDrawingInfoTests
{
    private const int StorageLayerId = 7;

    private static readonly MetadataV2Object Zoning = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res.zoning", Name = "zoning" },
        Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon },
    };

    [UnitTest]
    public void ConvertWithDowngrades_SldRulePerZone_FoldsIntoUniqueValueRenderer()
    {
        var conversion = ConvertSld(Rules(
            EqualityRule("R1", "#ff0000"),
            EqualityRule("C1", "#00ff00"),
            EqualityRule("I1", "#0000ff")));

        conversion.Downgrades.Should().BeEmpty();
        var renderer = Renderer(conversion);
        renderer.GetProperty("type").GetString().Should().Be("uniqueValue");
        renderer.GetProperty("field1").GetString().Should().Be("zone");
        renderer.GetProperty("uniqueValueInfos").EnumerateArray()
            .Select(info => info.GetProperty("value").GetString())
            .Should().Equal("R1", "C1", "I1");
    }

    [UnitTest]
    public void ConvertWithDowngrades_SldRangeRules_FoldIntoClassBreaksRenderer()
    {
        var conversion = ConvertSld(Rules(
            BetweenRule(0, 100, "#ff0000"),
            BetweenRule(100, 200, "#0000ff")));

        conversion.Downgrades.Should().BeEmpty();
        var renderer = Renderer(conversion);
        renderer.GetProperty("type").GetString().Should().Be("classBreaks");
        renderer.GetProperty("field").GetString().Should().Be("density");
        renderer.GetProperty("minValue").GetDouble().Should().Be(0d);
        renderer.GetProperty("classBreakInfos").EnumerateArray()
            .Select(info => info.GetProperty("classMaxValue").GetDouble())
            .Should().Equal(100d, 200d);
    }

    [UnitTest]
    public void ConvertWithDowngrades_UnfoldableFilter_ReportsTheDowngrade()
    {
        var conversion = ConvertSld(Rules(
            EqualityRule("R1", "#ff0000"),
            """
            <Rule><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>district</ogc:PropertyName><ogc:Literal>north</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
              <PolygonSymbolizer><Fill><CssParameter name="fill">#00ff00</CssParameter></Fill></PolygonSymbolizer></Rule>
            """));

        conversion.Downgrades.Should().ContainSingle()
            .Which.Code.Should().Be(StyleErrorCodes.DrawingInfoDowngraded);
    }

    [UnitTest]
    public void ConvertWithDowngrades_ElseFilterRule_BecomesTheDefaultSymbol()
    {
        var conversion = ConvertSld(Rules(
            EqualityRule("R1", "#ff0000"),
            EqualityRule("C1", "#00ff00"),
            """<Rule><ElseFilter/><PolygonSymbolizer><Fill><CssParameter name="fill">#808080</CssParameter></Fill></PolygonSymbolizer></Rule>"""));

        var renderer = Renderer(conversion);
        renderer.GetProperty("type").GetString().Should().Be("uniqueValue");
        renderer.GetProperty("uniqueValueInfos").GetArrayLength().Should().Be(2);
        renderer.GetProperty("defaultSymbol").GetProperty("color")[0].GetInt32().Should().Be(128);
    }

    [UnitTest]
    public void ConvertWithDowngrades_ClassifiedSldWithoutElseFilter_OmitsDefaultSymbol()
    {
        var conversion = ConvertSld(Rules(
            EqualityRule("R1", "#ff0000"),
            EqualityRule("C1", "#0000ff")));

        var renderer = Renderer(conversion);
        renderer.GetProperty("type").GetString().Should().Be("uniqueValue");
        renderer.TryGetProperty("defaultSymbol", out _).Should().BeFalse();
        renderer.TryGetProperty("defaultLabel", out _).Should().BeFalse();
        conversion.Downgrades.Should().BeEmpty();
    }

    [UnitTest]
    public void ConvertWithDowngrades_UnconditionalRuleBesideClasses_ReportsTheDowngrade()
    {
        var conversion = ConvertSld(Rules(
            EqualityRule("R1", "#ff0000"),
            """<Rule><PolygonSymbolizer><Fill><CssParameter name="fill">#808080</CssParameter></Fill></PolygonSymbolizer></Rule>"""));

        conversion.Downgrades.Should().ContainSingle().Which.Code.Should().Be(StyleErrorCodes.DrawingInfoDowngraded);
    }

    [UnitTest]
    public void ConvertWithDowngrades_SingleRangeRule_ReportsTheDowngrade()
    {
        var conversion = ConvertSld(Rules(BetweenRule(0, 100, "#ff0000")));

        conversion.Downgrades.Should().ContainSingle().Which.Code.Should().Be(StyleErrorCodes.DrawingInfoDowngraded);
    }

    [UnitTest]
    public void ConvertWithDowngrades_ClassesWithDifferentOpacity_FoldAndReportTheUniformPaint()
    {
        var conversion = ConvertSld(Rules(
            EqualityRule("R1", "#ff0000"),
            EqualityRule("C1", "#00ff00").Replace(
                "<CssParameter name=\"fill\">#00ff00</CssParameter>",
                "<CssParameter name=\"fill\">#00ff00</CssParameter><CssParameter name=\"fill-opacity\">0.5</CssParameter>",
                StringComparison.Ordinal)));

        Renderer(conversion).GetProperty("type").GetString().Should().Be("uniqueValue");
        conversion.Downgrades.Should().ContainSingle().Which.Guidance.Should().Contain("first class");
    }

    [UnitTest]
    public void ConvertWithDowngrades_InterpolatedColour_ReportsTheDowngrade()
    {
        const string mapLibreJson = """
            {"layers":[{"type":"fill","paint":{"fill-color":["interpolate",["linear"],["get","density"],0,"#ffffff",100,"#ff0000"]}}]}
            """;

        var conversion = MapLibreToGeoServicesConverter.ConvertWithDowngrades(
            mapLibreJson, new StyleLayerDescriptor(StorageLayerId, "zoning", MetadataV2GeometryType.Polygon));

        conversion.Downgrades.Should().ContainSingle()
            .Which.Guidance.Should().Contain("interpolate");
    }

    [UnitTest]
    public void ConvertWithDowngrades_PolygonSldRulesWithDifferingOutlineColor_ReportsDowngrade()
    {
        var conversion = ConvertSld(Rules(
            EqualityRuleWithStroke("R1", "#ff0000", new StrokeSpec("#111111", "1")),
            EqualityRuleWithStroke("C1", "#00ff00", new StrokeSpec("#ff00ff", "1"))));

        Renderer(conversion).GetProperty("type").GetString().Should().Be("uniqueValue");
        conversion.Downgrades.Should().ContainSingle()
            .Which.Code.Should().Be(StyleErrorCodes.DrawingInfoDowngraded);
    }

    [UnitTest]
    public void ConvertWithDowngrades_PolygonSldRulesWithDifferingOutlineWidth_ReportsDowngrade()
    {
        var conversion = ConvertSld(Rules(
            EqualityRuleWithStroke("R1", "#ff0000", new StrokeSpec("#333333", "1")),
            EqualityRuleWithStroke("C1", "#00ff00", new StrokeSpec("#333333", "3"))));

        Renderer(conversion).GetProperty("type").GetString().Should().Be("uniqueValue");
        conversion.Downgrades.Should().ContainSingle()
            .Which.Code.Should().Be(StyleErrorCodes.DrawingInfoDowngraded);
    }

    [UnitTest]
    public void ConvertWithDowngrades_PolygonSldRulesWithDifferingOutlineOpacityAndDash_ReportsDowngrade()
    {
        var ruleA = """
            <Rule><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>zone</ogc:PropertyName><ogc:Literal>R1</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
              <PolygonSymbolizer><Fill><CssParameter name="fill">#ff0000</CssParameter></Fill>
              <Stroke><CssParameter name="stroke">#333333</CssParameter><CssParameter name="stroke-opacity">1.0</CssParameter></Stroke></PolygonSymbolizer></Rule>
            """;
        var ruleB = """
            <Rule><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>zone</ogc:PropertyName><ogc:Literal>C1</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
              <PolygonSymbolizer><Fill><CssParameter name="fill">#00ff00</CssParameter></Fill>
              <Stroke><CssParameter name="stroke">#333333</CssParameter><CssParameter name="stroke-opacity">0.4</CssParameter><CssParameter name="stroke-dasharray">4 2</CssParameter></Stroke></PolygonSymbolizer></Rule>
            """;

        var conversion = ConvertSld(Rules(ruleA, ruleB));

        Renderer(conversion).GetProperty("type").GetString().Should().Be("uniqueValue");
        conversion.Downgrades.Should().ContainSingle()
            .Which.Code.Should().Be(StyleErrorCodes.DrawingInfoDowngraded);
    }

    [UnitTest]
    public void ConvertWithDowngrades_PolygonSldRulesWithMissingOutlineOnOneRule_ReportsDowngrade()
    {
        var ruleWithoutStroke = """
            <Rule><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>zone</ogc:PropertyName><ogc:Literal>C1</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
              <PolygonSymbolizer><Fill><CssParameter name="fill">#00ff00</CssParameter></Fill></PolygonSymbolizer></Rule>
            """;

        var conversion = ConvertSld(Rules(
            EqualityRuleWithStroke("R1", "#ff0000", new StrokeSpec("#333333", "1")),
            ruleWithoutStroke));

        Renderer(conversion).GetProperty("type").GetString().Should().Be("uniqueValue");
        conversion.Downgrades.Should().ContainSingle()
            .Which.Code.Should().Be(StyleErrorCodes.DrawingInfoDowngraded);
    }

    [UnitTest]
    public void ConvertWithDowngrades_PolygonSldRulesWithUniformOutlines_ReportsNoDowngrade()
    {
        var conversion = ConvertSld(Rules(
            EqualityRuleWithStroke("R1", "#ff0000", new StrokeSpec("#333333", "2")),
            EqualityRuleWithStroke("C1", "#00ff00", new StrokeSpec("#333333", "2.0"))));

        Renderer(conversion).GetProperty("type").GetString().Should().Be("uniqueValue");
        conversion.Downgrades.Should().BeEmpty();
    }

    private readonly record struct StrokeSpec(string Color, string Width);

    private static string EqualityRuleWithStroke(string zone, string fill, StrokeSpec stroke) => $"""
        <Rule><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>zone</ogc:PropertyName><ogc:Literal>{zone}</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
          <PolygonSymbolizer><Fill><CssParameter name="fill">{fill}</CssParameter></Fill>
          <Stroke><CssParameter name="stroke">{stroke.Color}</CssParameter><CssParameter name="stroke-width">{stroke.Width}</CssParameter></Stroke></PolygonSymbolizer></Rule>
        """;

    private static DrawingInfoConversion ConvertSld(string sld)
    {
        var converted = SldToMapLibreConverter.Convert(SldParser.Parse(sld));
        var style = AdminSldStyleEndpoints.BuildMapLibreStyleElement(Zoning, StorageLayerId, converted.Layers);
        return MapLibreToGeoServicesConverter.ConvertWithDowngrades(
            style.GetRawText(), StyleLayerDescriptor.FromResource(Zoning, StorageLayerId));
    }

    private static JsonElement Renderer(DrawingInfoConversion conversion)
    {
        using var document = JsonDocument.Parse(conversion.DrawingInfoJson);
        return document.RootElement.GetProperty("renderer").Clone();
    }

    private static string EqualityRule(string zone, string fill) => $"""
        <Rule><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>zone</ogc:PropertyName><ogc:Literal>{zone}</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
          <PolygonSymbolizer><Fill><CssParameter name="fill">{fill}</CssParameter></Fill><Stroke><CssParameter name="stroke">#333333</CssParameter></Stroke></PolygonSymbolizer></Rule>
        """;

    private static string BetweenRule(int lower, int upper, string fill) => $"""
        <Rule><ogc:Filter><ogc:PropertyIsBetween><ogc:PropertyName>density</ogc:PropertyName>
          <ogc:LowerBoundary><ogc:Literal>{lower}</ogc:Literal></ogc:LowerBoundary><ogc:UpperBoundary><ogc:Literal>{upper}</ogc:Literal></ogc:UpperBoundary></ogc:PropertyIsBetween></ogc:Filter>
          <PolygonSymbolizer><Fill><CssParameter name="fill">{fill}</CssParameter></Fill></PolygonSymbolizer></Rule>
        """;

    private static string Rules(params string[] rules) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>zoning</Name><UserStyle><FeatureTypeStyle>
            {string.Join("\n", rules)}
          </FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;
}
