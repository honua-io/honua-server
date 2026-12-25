// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public class StyleDocumentWithheldFieldsTests
{
    private static readonly HashSet<string> Withheld = new(["notes"], StringComparer.OrdinalIgnoreCase);

    [UnitTest]
    public void MapLibre_DropsLayersFilteredOnAWithheldFieldAndPropertiesReadingOne()
    {
        const string style = """
            {"version":8,"layers":[
              {"id":"classes","type":"circle","paint":{"circle-radius":4,"circle-color":["match",["get","Notes"],"Confidential","#f00","#00f"]}},
              {"id":"legacy","type":"circle","filter":["==","notes","Restricted"]},
              {"id":"labels","type":"symbol","layout":{"text-field":"{notes}","text-size":12}},
              {"id":"plain","type":"circle","paint":{"circle-color":"#123456"}}]}
            """;

        var result = JsonNode.Parse(StyleDocumentWithheldFields.WithoutWithheldMapLibre(style, Withheld)!)!;

        var layers = result["layers"]!.AsArray().Select(layer => layer!["id"]!.GetValue<string>());
        layers.Should().Equal("classes", "labels", "plain");
        result.ToJsonString().Should().NotContain("Confidential").And.NotContain("Restricted").And.NotContain("notes");
        result["layers"]![0]!["paint"]!["circle-radius"]!.GetValue<int>().Should().Be(4);
        result["layers"]![2]!["paint"]!["circle-color"]!.GetValue<string>().Should().Be("#123456");
    }

    [UnitTest]
    public void MapLibre_WithNothingWithheld_ReturnsTheDocumentUnchanged()
    {
        const string style = """{"version":8,"layers":[{"id":"a","filter":["==",["get","notes"],"x"]}]}""";

        StyleDocumentWithheldFields.WithoutWithheldMapLibre(style, new HashSet<string>()).Should().Be(style);
    }

    [UnitTest]
    public void DrawingInfo_FallsBackToTheDefaultSymbolAndDropsLabelClassesOverAWithheldField()
    {
        const string drawingInfo = """
            {"renderer":{"type":"uniqueValue","field1":"NOTES","defaultSymbol":{"type":"esriSMS","color":[1,2,3,255]},
              "uniqueValueInfos":[{"value":"Confidential","symbol":{"type":"esriSMS"}}]},
             "labelingInfo":[{"labelExpressionInfo":{"expression":"$feature.notes"}},{"where":"notes = 'Restricted'","labelExpression":"[name]"},
               {"labelExpression":"[name]"}]}
            """;

        var result = JsonNode.Parse(StyleDocumentWithheldFields.WithoutWithheldDrawingInfo(drawingInfo, Withheld))!;

        result["renderer"]!["type"]!.GetValue<string>().Should().Be("simple");
        result["renderer"]!["symbol"]!["color"]!.AsArray().Should().HaveCount(4);
        result["labelingInfo"]!.AsArray().Should().ContainSingle();
        result.ToJsonString().Should().NotContain("Confidential").And.NotContain("Restricted").And.NotContain("notes");
    }

    [UnitTest]
    public void Sld_DropsRulesFilteredOnAWithheldFieldAndSymbolizersReadingOne()
    {
        const string sld = """
            <?xml version="1.0" encoding="UTF-8"?>
            <StyledLayerDescriptor xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc"><NamedLayer><UserStyle><FeatureTypeStyle>
              <Rule><Name>secret</Name><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>notes</ogc:PropertyName><ogc:Literal>Confidential</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter><PointSymbolizer/></Rule>
              <Rule><Name>all</Name><PointSymbolizer/><TextSymbolizer><Label><ogc:PropertyName> notes </ogc:PropertyName></Label></TextSymbolizer></Rule>
              <Rule><Name>literal</Name><LineSymbolizer/><TextSymbolizer><Label>Note: {notes}</Label></TextSymbolizer></Rule>
            </FeatureTypeStyle></UserStyle></NamedLayer></StyledLayerDescriptor>
            """;

        var result = StyleDocumentWithheldFields.WithoutWithheldSld(sld, Withheld);

        result.Should().StartWith("<?xml").And.Contain("<Name>all</Name>").And.Contain("<PointSymbolizer />").And.Contain("<LineSymbolizer />");
        result.Should().NotContain("Confidential").And.NotContain("notes").And.NotContain("TextSymbolizer");
    }

    [UnitTest]
    public void Sld_WithNothingToRemove_KeepsTheNamesTheStyleWrote()
    {
        const string sld = """
            <!--legend--><StyledLayerDescriptor xmlns="http://www.opengis.net/sld" xmlns:parcelstyle="urn:example:style" version="1.0.0"><Rule><Filter xmlns="http://www.opengis.net/ogc"><PropertyIsEqualTo><PropertyName>name</PropertyName><Literal>a</Literal></PropertyIsEqualTo></Filter></Rule><Rule><ElseFilter /><parcelstyle:hint></parcelstyle:hint></Rule></StyledLayerDescriptor>
            """;

        StyleDocumentWithheldFields.WithoutWithheldSld(sld, Withheld).Should().Be(sld);
    }

    [UnitTest]
    public void MapLibre_KeepsLayoutVisibilityAndReturnsNullForADocumentThatIsNotJson()
    {
        var withheldNone = new HashSet<string>(["none"], StringComparer.OrdinalIgnoreCase);
        const string style = """{"version":8,"layers":[{"id":"a","layout":{"visibility":"none"}}]}""";

        StyleDocumentWithheldFields.WithoutWithheldMapLibre(style, withheldNone).Should().Contain("\"visibility\":\"none\"");
        StyleDocumentWithheldFields.WithoutWithheldMapLibre("not json", Withheld).Should().BeNull();
    }

    [UnitTest]
    public void MapLibre_DropsSourcePropertiesAndMetadataNamingAWithheldField()
    {
        const string style = """
            {"version":8,"metadata":{"legendField":"notes"},
             "sources":{"parcels":{"type":"vector","url":"/tiles.json","promoteId":"notes"}},"layers":[]}
            """;

        var result = StyleDocumentWithheldFields.WithoutWithheldMapLibre(style, Withheld)!;

        result.Should().NotContain("notes").And.Contain("\"url\":\"/tiles.json\"");
    }

    [UnitTest]
    public void MapLibre_KeepsSourceTileTemplatesWhenAWithheldFieldIsNamedLikeAPlaceholder()
    {
        var withheldX = new HashSet<string>(["x", "vector"], StringComparer.OrdinalIgnoreCase);
        const string style = """{"version":8,"sources":{"s":{"type":"vector","tiles":["/t/{z}/{x}/{y}.pbf"],"promoteId":"x"}},"layers":[]}""";

        var result = StyleDocumentWithheldFields.WithoutWithheldMapLibre(style, withheldX)!;

        result.Should().Contain("\"type\":\"vector\"").And.Contain("{x}").And.NotContain("promoteId");
    }

    [UnitTest]
    public void Sld_WithDtdDeclaration_FailsClosedWithEmptySld()
    {
        const string xxeSld = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE foo [ <!ENTITY xxe "secret"> ]>
            <StyledLayerDescriptor xmlns="http://www.opengis.net/sld">
              <NamedLayer><Name>&xxe;</Name></NamedLayer>
            </StyledLayerDescriptor>
            """;

        var result = StyleDocumentWithheldFields.WithoutWithheldSld(xxeSld, Withheld);

        result.Should().Be(StyleDocumentWithheldFields.EmptySldStyle);
        result.Should().NotContain("secret");
    }

    [UnitTest]
    public void Sld_WithExcessiveNestingDepth_FailsClosedWithEmptySld()
    {
        var openTags = string.Concat(Enumerable.Repeat("<a>", 70));
        var closeTags = string.Concat(Enumerable.Repeat("</a>", 70));
        var deepSld = $"""<?xml version="1.0" encoding="UTF-8"?>{openTags}notes{closeTags}""";

        var result = StyleDocumentWithheldFields.WithoutWithheldSld(deepSld, Withheld);

        result.Should().Be(StyleDocumentWithheldFields.EmptySldStyle);
    }

    [UnitTest]
    public void MapLibre_SingleLayerObject_StripsPropertiesReferencingAWithheldField()
    {
        const string style = """
            {"type":"circle","paint":{"circle-radius":4,"circle-color":["match",["get","notes"],"Confidential","#f00","#00f"]},"layout":{"visibility":"visible","text-field":"{notes}"}}
            """;

        var result = JsonNode.Parse(StyleDocumentWithheldFields.WithoutWithheldMapLibre(style, Withheld)!)!;

        result["type"]!.GetValue<string>().Should().Be("circle");
        result["paint"]!["circle-radius"]!.GetValue<int>().Should().Be(4);
        result["paint"]!["circle-color"].Should().BeNull();
        result["layout"]!["text-field"].Should().BeNull();
        result["layout"]!["visibility"]!.GetValue<string>().Should().Be("visible");
        result.ToJsonString().Should().NotContain("Confidential").And.NotContain("notes");
    }

    [UnitTest]
    public void MapLibre_SingleLayerObject_WithFilterOnAWithheldField_ReturnsEmptyStyle()
    {
        const string style = """
            {"type":"circle","filter":["==",["get","notes"],"Confidential"],"paint":{"circle-color":"#f00"}}
            """;

        var result = StyleDocumentWithheldFields.WithoutWithheldMapLibre(style, Withheld);

        result.Should().Be(StyleDocumentWithheldFields.EmptyMapLibreStyle);
        result.Should().NotContain("Confidential").And.NotContain("notes");
    }
}
