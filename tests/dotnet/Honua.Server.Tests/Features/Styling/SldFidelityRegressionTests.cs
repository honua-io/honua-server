// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Styling.Sld;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
[Trait("Component", "Styling")]
public sealed class SldFidelityRegressionTests
{
    [UnitTest]
    public void SldToMapLibre_FilterWithLeadingZeroCode_KeepsLiteralAsString()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>states</Name><UserStyle><FeatureTypeStyle><Rule><Name>ca</Name>
            <ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>statefp</ogc:PropertyName><ogc:Literal>06</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#ff0000</CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.HasErrors.Should().BeFalse();
        var literal = conversion.Layers.Should().ContainSingle().Subject.Filter!.Value.Items![2];
        literal.Kind.Should().Be(MapLibreExpressionKind.String);
        literal.StringValue.Should().Be("06");
    }

    [UnitTest]
    public void SldToMapLibre_FilterWithCanonicalNumber_StillParsesAsNumber()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>states</Name><UserStyle><FeatureTypeStyle><Rule><Name>pop</Name>
            <ogc:Filter><ogc:PropertyIsGreaterThan><ogc:PropertyName>rank</ogc:PropertyName><ogc:Literal>6</ogc:Literal></ogc:PropertyIsGreaterThan></ogc:Filter>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#00ff00</CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        var literal = conversion.Layers.Should().ContainSingle().Subject.Filter!.Value.Items![2];
        literal.Kind.Should().Be(MapLibreExpressionKind.Number);
        literal.NumberValue.Should().Be(6d);
    }

    [UnitTest]
    public void SldToMapLibre_StrokeLineJoinMitre_NormalizesToMiterForLineAndPolygonOutline()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld">
          <NamedLayer><Name>features</Name><UserStyle><FeatureTypeStyle><Rule><Name>styled</Name>
            <LineSymbolizer><Stroke><CssParameter name="stroke">#112233</CssParameter><CssParameter name="stroke-linejoin">mitre</CssParameter><CssParameter name="stroke-linecap">square</CssParameter></Stroke></LineSymbolizer>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#aabbcc</CssParameter></Fill><Stroke><CssParameter name="stroke">#445566</CssParameter><CssParameter name="stroke-linejoin">mitre</CssParameter><CssParameter name="stroke-linecap">round</CssParameter></Stroke></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.HasErrors.Should().BeFalse();
        var line = conversion.Layers.Single(l => l.Type == "line" && l.Paint!["line-color"].StringValue == "#112233");
        line.Layout!["line-join"].StringValue.Should().Be("miter");
        line.Layout["line-cap"].StringValue.Should().Be("square");

        var outline = conversion.Layers.Single(l => l.Type == "line" && l.Paint!["line-color"].StringValue == "#445566");
        outline.Layout!["line-join"].StringValue.Should().Be("miter");
        outline.Layout["line-cap"].StringValue.Should().Be("round");
    }

    [UnitTest]
    public void SldToMapLibre_UnsupportedProperties_EmitDiagnosticsInsteadOfDroppingSilently()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>mixed</Name><UserStyle><FeatureTypeStyle><Rule><Name>rule1</Name>
            <PointSymbolizer><Graphic><Mark><WellKnownName>square</WellKnownName><Fill><CssParameter name="fill">#ff0000</CssParameter></Fill><Stroke><CssParameter name="stroke">#000000</CssParameter></Stroke></Mark><Size>12</Size></Graphic></PointSymbolizer>
            <TextSymbolizer>
              <Label><ogc:PropertyName>name</ogc:PropertyName> - <ogc:PropertyName>code</ogc:PropertyName></Label>
              <Font><CssParameter name="font-family">Open Sans</CssParameter><CssParameter name="font-size">12</CssParameter><CssParameter name="font-style">italic</CssParameter><CssParameter name="font-weight">bold</CssParameter></Font>
            </TextSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.Diagnostics.Select(d => d.Construct)
            .Should().Contain(["Mark.Stroke", "Font.font-style", "Font.font-weight", "TextSymbolizer.Label"]);
    }

    [UnitTest]
    public void MapLibreToSld_RgbaFillColor_ExportsHexAndOpacity()
    {
        var layer = new MapLibreStyleLayer
        {
            Id = "p",
            Type = "fill",
            Paint = new Dictionary<string, MapLibreExpression> { ["fill-color"] = new("rgba(255,0,0,0.5)") }
        };

        var doc = XDocument.Parse(MapLibreToSldConverter.Export([layer], "parcels").SldXml);
        var ns = XNamespace.Get("http://www.opengis.net/sld");
        var cssParams = doc.Descendants(ns + "CssParameter")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Value);

        cssParams["fill"].Should().Be("#ff0000");
        double.Parse(cssParams["fill-opacity"], CultureInfo.InvariantCulture).Should().BeApproximately(0.5d, 0.01d);
    }

    [UnitTheory]
    [InlineData("PropertyIsEqualTo", "==")]
    [InlineData("PropertyIsNotEqualTo", "!=")]
    public void SldToMapLibre_EqualityWithNumberText_ComparesTextSoBothStoredTypesMatch(string predicate, string expectedOperator)
    {
        var filter = ConvertFilter(predicate, "12").Layers.Should().ContainSingle().Subject.Filter!.Value;

        filter.Items![0].StringValue.Should().Be(expectedOperator);
        filter.Items[1].Items![0].StringValue.Should().Be("to-string");
        filter.Items[1].Items![1].Items![1].StringValue.Should().Be("code");
        filter.Items[2].Kind.Should().Be(MapLibreExpressionKind.String);
        filter.Items[2].StringValue.Should().Be("12");
    }

    [UnitTest]
    public void SldToMapLibre_EqualityWithOtherNumberSpelling_ComparesNumbersAndWarns()
    {
        var conversion = ConvertFilter("PropertyIsEqualTo", "12.0");

        conversion.Layers.Should().ContainSingle().Subject.Filter!.Value.Items![2].NumberValue.Should().Be(12d);
        conversion.Diagnostics.Should().ContainSingle(d => d.Construct == "Literal" && d.Message.Contains("12.0"));
    }

    [UnitTheory]
    [InlineData("PropertyIsEqualTo")]
    [InlineData("PropertyIsNotEqualTo")]
    public void SldRoundTrip_EqualityWithNumberText_KeepsTheFilter(string predicate)
    {
        var export = MapLibreToSldConverter.Export([.. ConvertFilter(predicate, "12").Layers], "parcels");

        export.Diagnostics.Should().BeEmpty();
        var ogc = XNamespace.Get("http://www.opengis.net/ogc");
        var comparison = XDocument.Parse(export.SldXml).Descendants(ogc + predicate).Should().ContainSingle().Subject;
        comparison.Element(ogc + "PropertyName")!.Value.Should().Be("code");
        comparison.Element(ogc + "Literal")!.Value.Should().Be("12");
    }

    [UnitTest]
    public void SldToMapLibre_RecodeWithNumberTextLabels_MatchesOnText()
    {
        var match = ConvertRecode("12").Layers.Should().ContainSingle().Subject.Paint!["fill-color"].Items!;

        match[1].Items![0].StringValue.Should().Be("to-string");
        match[2].Kind.Should().Be(MapLibreExpressionKind.String);
        match[2].StringValue.Should().Be("12");
    }

    [UnitTest]
    public void SldToMapLibre_RecodeWithOtherNumberSpelling_ComparesNumbersAndWarns()
    {
        var conversion = ConvertRecode("12.0");

        conversion.Layers.Should().ContainSingle().Subject.Paint!["fill-color"].Items![2].NumberValue.Should().Be(12d);
        conversion.Diagnostics.Should().ContainSingle(d => d.Construct == "Recode" && d.Message.Contains("code"));
    }

    [UnitTheory]
    [MemberData(nameof(StoredTwelves))]
    public void SldToMapLibre_NumberTextInFilterAndRecode_MatchesEveryStoredTypeWhenTheServerDraws(object stored)
    {
        var properties = ImmutableDictionary<string, object?>.Empty.Add("code", stored);
        var zoom = RenderZoom.NotDerivable("this test evaluates no zoom expression");
        var filter = ConvertFilter("PropertyIsEqualTo", "12").Layers.Single().Filter!.Value;
        var color = ConvertRecode("12").Layers.Single().Paint!["fill-color"];

        ExpressionEvaluator.Evaluate(filter, properties, zoom).Should().Be(true);
        ExpressionEvaluator.Evaluate(color, properties, zoom).Should().Be("#ff0000");
    }

    public static TheoryData<object> StoredTwelves => new() { "12", 12, 12L, 12d, 12.00m };

    [UnitTheory]
    [InlineData("<ogc:PropertyName>name</ogc:PropertyName><ogc:Literal> Rd</ogc:Literal>", "TextSymbolizer.Label")]
    [InlineData("<ogc:Add><ogc:Literal>1</ogc:Literal><ogc:Literal>2</ogc:Literal></ogc:Add>", "Add")]
    public void SldToMapLibre_LabelPartThatIsNotConverted_EmitsDiagnostic(string label, string expectedConstruct)
    {
        var xml = $"""
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>roads</Name><UserStyle><FeatureTypeStyle><Rule><Name>labels</Name>
            <TextSymbolizer><Label>{label}</Label></TextSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.Diagnostics.Should().ContainSingle(d => d.Construct == expectedConstruct);
    }

    [UnitTheory]
    [InlineData("red", "#ff0000")]
    [InlineData("#f00", "#ff0000")]
    [InlineData("#FF8800", "#FF8800")]
    public void MapLibreToSld_ColorSpellings_ExportSixDigitHex(string color, string expected)
    {
        var export = ExportFill(color);

        export.Diagnostics.Should().BeEmpty();
        FillOf(export).Should().Be(expected);
    }

    [UnitTest]
    public void MapLibreToSld_UnreadableColor_IsOmittedWithDiagnostic()
    {
        var export = ExportFill("not-a-color");

        export.Diagnostics.Should().ContainSingle(d => d.Construct == "fill-color");
        FillOf(export).Should().BeNull();
    }

    [UnitTest]
    public void ExportDiagnosticHeader_MoreThanAHeaderCanCarry_HoldsTheFirstEntriesAsValidJson()
    {
        var layers = Enumerable.Range(0, 400).Select(index => new MapLibreStyleLayer
        {
            Id = $"layer-{index}",
            Type = "fill",
            Paint = new Dictionary<string, MapLibreExpression> { ["fill-color"] = new(5d) }
        }).ToArray();
        var diagnostics = MapLibreToSldConverter.Export(layers, "parcels").Diagnostics;

        var header = AdminSldStyleEndpoints.FormatDiagnosticHeader(diagnostics);

        header.Length.Should().BeLessThan(5 * 1024);
        using var entries = JsonDocument.Parse(header);
        entries.RootElement[0].GetProperty("ruleName").GetString().Should().Be("layer-0");
        entries.RootElement.GetArrayLength().Should().BeInRange(1, diagnostics.Length - 1);
    }

    [UnitTest]
    public void ExportDiagnosticHeader_SingleDiagnosticOverLimit_ReturnsTruncatedValidJsonEntry()
    {
        var diagnostics = new[]
        {
            new SldConversionDiagnostic
            {
                Severity = SldDiagnosticSeverity.Warning,
                Construct = "fill-color",
                RuleName = "oversized-rule",
                Message = new string('x', 5000)
            }
        };

        var header = AdminSldStyleEndpoints.FormatDiagnosticHeader(diagnostics);

        header.Length.Should().BeLessThanOrEqualTo(4096);
        using var entries = JsonDocument.Parse(header);
        entries.RootElement.GetArrayLength().Should().Be(1);
        entries.RootElement[0].GetProperty("construct").GetString().Should().Be("fill-color");
        entries.RootElement[0].GetProperty("ruleName").GetString().Should().Be("oversized-rule");
        entries.RootElement[0].GetProperty("message").GetString().Should().EndWith("...");
    }

    private static SldConversionResult ConvertFilter(string predicate, string literal) => SldToMapLibreConverter.Convert(SldParser.Parse($"""
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>parcels</Name><UserStyle><FeatureTypeStyle><Rule><Name>class</Name>
            <ogc:Filter><ogc:{predicate}><ogc:PropertyName>code</ogc:PropertyName><ogc:Literal>{literal}</ogc:Literal></ogc:{predicate}></ogc:Filter>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#ff0000</CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """));

    private static SldConversionResult ConvertRecode(string firstKey) => SldToMapLibreConverter.Convert(SldParser.Parse($"""
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>parcels</Name><UserStyle><FeatureTypeStyle><Rule><Name>codes</Name>
            <PolygonSymbolizer><Fill><CssParameter name="fill"><ogc:Function name="Recode"><ogc:PropertyName>code</ogc:PropertyName><ogc:Literal>{firstKey}</ogc:Literal><ogc:Literal>#ff0000</ogc:Literal><ogc:Literal>13</ogc:Literal><ogc:Literal>#00ff00</ogc:Literal></ogc:Function></CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """));

    private static SldExportResult ExportFill(string color) => MapLibreToSldConverter.Export(
        [new MapLibreStyleLayer { Id = "p", Type = "fill", Paint = new Dictionary<string, MapLibreExpression> { ["fill-color"] = new(color) } }],
        "parcels");

    private static string? FillOf(SldExportResult export)
        => XDocument.Parse(export.SldXml).Descendants(XNamespace.Get("http://www.opengis.net/sld") + "CssParameter")
            .SingleOrDefault(parameter => parameter.Attribute("name")!.Value == "fill")?.Value;
}
