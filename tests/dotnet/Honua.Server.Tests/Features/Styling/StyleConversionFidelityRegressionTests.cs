// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
[Trait("Component", "Styling")]
public sealed class StyleConversionFidelityRegressionTests
{
    private static readonly StyleLayerDescriptor Polygons = new(1, "parcels", MetadataV2GeometryType.Polygon);

    [UnitTest]
    public void GeoServicesToMapLibre_MultiFieldUniqueValue_ReportsUnsupported()
    {
        const string json = """
        {"renderer":{"type":"uniqueValue","field1":"a","field2":"b","fieldDelimiter":",",
          "uniqueValueInfos":[{"value":"x,y","symbol":{"type":"esriSFS","color":[255,0,0,255]}}]}}
        """;

        using var doc = JsonDocument.Parse(json);
        var result = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Polygons);

        result.Unsupported.Should().Contain(u =>
            u.Code == StyleErrorCodes.RendererTypeUnsupported
            && u.Guidance.Contains("field2", StringComparison.Ordinal));
    }

    [UnitTest]
    public void GeoServicesToMapLibre_NormalizedClassBreaks_ReportsUnsupported()
    {
        const string json = """
        {"renderer":{"type":"classBreaks","field":"pop","normalizationField":"area","normalizationType":"byField",
          "classBreakInfos":[{"classMinValue":0,"classMaxValue":10,"symbol":{"type":"esriSFS","color":[0,255,0,255]}}]}}
        """;

        using var doc = JsonDocument.Parse(json);
        var result = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Polygons);

        result.Unsupported.Should().Contain(u =>
            u.Code == StyleErrorCodes.RendererTypeUnsupported
            && u.Guidance.Contains("normalizationField", StringComparison.Ordinal));
    }

    [UnitTest]
    public void LayerRendererValidation_UnknownSecondaryOrNormalizationField_ReturnsProblem()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r1", Name = "parcels" },
            Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon },
            SchemaFields =
            [
                new MetadataV2Field { Name = "a", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "pop", Type = MetadataV2FieldType.Integer }
            ]
        };

        using var uvDoc = JsonDocument.Parse("""{"renderer":{"type":"uniqueValue","field1":"a","field2":"missing"}}""");
        LayerRendererValidation.FindProblem(uvDoc.RootElement, resource)
            .Should().Contain("field2").And.Contain("missing");

        using var cbDoc = JsonDocument.Parse("""{"renderer":{"type":"classBreaks","field":"pop","normalizationField":"area"}}""");
        LayerRendererValidation.FindProblem(cbDoc.RootElement, resource)
            .Should().Contain("normalizationField").And.Contain("area");
    }

    [UnitTest]
    public async Task OgcStyleProjection_GetStylesheetSldWithUnconvertibleFilter_ReportsDiagnostics()
    {
        const string style = """
        {"version":8,"sources":{"s":{"type":"vector"}},"layers":[
          {"id":"classified","type":"fill","source":"s","source-layer":"parcels",
           "filter":["match",["get","kind"],"a",true,false],"paint":{"fill-color":"rgba(10,20,30,1)"}}]}
        """;
        var layerStyles = Substitute.For<ILayerStyleCatalog>();
        layerStyles.GetLayerStyleAsync(101, Arg.Any<CancellationToken>())
            .Returns(new LayerStyleDefinition { LayerId = 101, MapLibreStyleJson = style });
        var projection = new OgcStyleProjection(BuildGraph(), Substitute.For<ILayerStyleService>(), layerStyles, new GeoServicesStyleConverter());

        var sheet = await projection.GetPublishedStylesheetAsync("res-1", OgcStyleEncoding.Sld10);

        sheet.Should().NotBeNull();
        string.Join(" | ", sheet!.Diagnostics!).Should().Contain("match");
    }

    [UnitTest]
    public async Task OgcStyleProjection_UpdateStyleFromDrawingInfo_ForwardsBackConversionDowngrades()
    {
        const string drawingInfo = """
        {"renderer":{"type":"simple","symbol":{"type":"esriSFS","color":[255,0,0,255]}},
         "labelingInfo":[{"labelExpression":"[name]","symbol":{"type":"esriTS","color":[0,0,0,255]}}]}
        """;
        var styles = Substitute.For<ILayerStyleService>();
        styles.UpdateStyleAsync(Arg.Any<MetadataV2Object>(), 101, Arg.Any<JsonElement?>(), Arg.Any<JsonElement?>(),
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => ToUpdateResult(call.ArgAt<JsonElement?>(2)!.Value.GetRawText()));
        var projection = new OgcStyleProjection(BuildGraph(), styles, Substitute.For<ILayerStyleCatalog>(), new GeoServicesStyleConverter());

        var result = await projection.UpdateStyleFromDrawingInfoAsync("res-1", drawingInfo, new OgcStyleWriteOptions());

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        string.Join(" | ", result.UnsupportedSymbolizers!).Should().Contain("labelingInfo");
    }

    [UnitTest]
    public async Task OgcStyleProjection_UpdateLayerStyle_ForwardsBackConversionDowngrades()
    {
        const string style = """
        {"version":8,"sources":{"s":{"type":"vector"}},"layers":[
          {"id":"p","type":"fill","source":"s","source-layer":"parcels","paint":{"fill-color":"#ff0000"}},
          {"id":"l","type":"symbol","source":"s","source-layer":"parcels","layout":{"text-field":"{name}"}}]}
        """;
        var styles = Substitute.For<ILayerStyleService>();
        styles.UpdateMapLibreStyleIfVersionAsync(Arg.Any<MetadataV2Object>(), Arg.Any<ConditionalLayerStyle>(), Arg.Any<CancellationToken>())
            .Returns(call => ToUpdateResult(call.ArgAt<ConditionalLayerStyle>(1).MapLibreStyle.GetRawText()));
        var projection = new OgcStyleProjection(BuildGraph(), styles, Substitute.For<ILayerStyleCatalog>(), new GeoServicesStyleConverter());

        var result = await projection.UpdateLayerStyleAsync(new OgcLayerStyleWrite(101, style, new OgcStyleWriteOptions { ExpectedVersion = 1 }));

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        string.Join(" | ", result.UnsupportedSymbolizers!).Should().Contain("labelingInfo");
    }

    [UnitTest]
    public void MapLibreToGeoServices_GroupedMatchLabels_ExpandsIntoIndividualUniqueValues()
    {
        const string style = """
        {"version":8,"sources":{"s":{"type":"vector"}},"layers":[
          {"id":"parcels","type":"fill","source":"s","source-layer":"parcels",
           "paint":{"fill-color":["match",["get","kind"],["a","b"],"#ff0000","c","#00ff00","#0000ff"]}}]}
        """;

        using var doc = JsonDocument.Parse(MapLibreToGeoServicesConverter.ConvertWithDowngrades(style, Polygons).DrawingInfoJson);
        var values = doc.RootElement.GetProperty("renderer").GetProperty("uniqueValueInfos")
            .EnumerateArray().Select(info => info.GetProperty("value").GetString()).ToArray();

        values.Should().BeEquivalentTo(["a", "b", "c"]);
    }

    [UnitTest]
    public void MapLibreToGeoServices_GroupedMatchLabelsOnSizeAndWidth_ApplyToEveryGroupedValue()
    {
        const string style = """
        {"version":8,"sources":{"s":{"type":"vector"}},"layers":[
          {"id":"wells","type":"circle","source":"s","source-layer":"wells","paint":{
            "circle-color":["match",["get","kind"],["a","b"],"#ff0000","c","#00ff00","#0000ff"],
            "circle-radius":["match",["get","kind"],["a","b"],9,"c",3,1],
            "circle-stroke-width":["match",["get","kind"],["a","b"],4,"c",2,1]}}]}
        """;
        var points = new StyleLayerDescriptor(1, "wells", MetadataV2GeometryType.Point);

        using var doc = JsonDocument.Parse(MapLibreToGeoServicesConverter.ConvertWithDowngrades(style, points).DrawingInfoJson);
        var symbols = doc.RootElement.GetProperty("renderer").GetProperty("uniqueValueInfos").EnumerateArray()
            .ToDictionary(info => info.GetProperty("value").GetString()!, info => info.GetProperty("symbol"));

        symbols["a"].GetProperty("size").GetDouble().Should().Be(13.5);
        symbols["b"].GetProperty("size").GetDouble().Should().Be(13.5);
        symbols["c"].GetProperty("size").GetDouble().Should().Be(4.5);
        symbols["b"].GetProperty("outline").GetProperty("width").GetDouble().Should().Be(3);
    }

    [UnitTest]
    public void MapLibreToGeoServices_BooleanMatchLabelsOnSize_ApplyToTheirValue()
    {
        const string style = """
        {"version":8,"sources":{"s":{"type":"vector"}},"layers":[
          {"id":"wells","type":"circle","source":"s","source-layer":"wells","paint":{
            "circle-color":["match",["get","open"],true,"#ff0000",false,"#00ff00","#0000ff"],
            "circle-radius":["match",["get","open"],true,9,false,3,1]}}]}
        """;
        var points = new StyleLayerDescriptor(1, "wells", MetadataV2GeometryType.Point);

        using var doc = JsonDocument.Parse(MapLibreToGeoServicesConverter.ConvertWithDowngrades(style, points).DrawingInfoJson);
        var sizes = doc.RootElement.GetProperty("renderer").GetProperty("uniqueValueInfos").EnumerateArray()
            .Select(info => info.GetProperty("symbol").GetProperty("size").GetDouble());

        sizes.Should().Equal(13.5, 4.5);
    }

    [UnitTest]
    public void MapLibreToGeoServices_GroupedMatchLabelsOnIconImage_ExpandsIntoIndividualUniqueValues()
    {
        const string style = """
        {"version":8,"sources":{"s":{"type":"vector"}},"layers":[
          {"id":"wells","type":"symbol","source":"s","source-layer":"wells",
           "layout":{"icon-image":["match",["get","kind"],["a","b"],"https://icons.example.test/red.png","c","https://icons.example.test/green.png","https://icons.example.test/blue.png"]}}]}
        """;
        var points = new StyleLayerDescriptor(1, "wells", MetadataV2GeometryType.Point);

        using var doc = JsonDocument.Parse(MapLibreToGeoServicesConverter.ConvertWithDowngrades(style, points).DrawingInfoJson);
        var values = doc.RootElement.GetProperty("renderer").GetProperty("uniqueValueInfos")
            .EnumerateArray().Select(info => info.GetProperty("value").GetString()).ToArray();

        values.Should().Equal("a", "b", "c");
    }

    [UnitTest]
    public void MapLibreStyleNormalizer_GroupedMatchLabelArray_IsAcceptedAndEmptyArrayIsRejected()
    {
        using var validDoc = JsonDocument.Parse(BuildMatchStyle("[\"a\",\"b\"]"));
        MapLibreStyleNormalizer.TryNormalize(validDoc.RootElement, Polygons, out _, out var validError)
            .Should().BeTrue(validError);

        using var invalidDoc = JsonDocument.Parse(BuildMatchStyle("[]"));
        MapLibreStyleNormalizer.TryNormalize(invalidDoc.RootElement, Polygons, out _, out var invalidError)
            .Should().BeFalse();
        invalidError.Should().Contain("match");
    }

    private static string BuildMatchStyle(string labelJson) => """
        {"version":8,"sources":{"layer-1":{"type":"vector","tiles":["/tiles/1/{z}/{x}/{y}.mvt"]}},"layers":[
          {"id":"parcels","type":"fill","source":"layer-1","source-layer":"layer",
           "paint":{"fill-color":["match",["get","kind"],__LABELS__,"#ff0000","#0000ff"]}}]}
        """.Replace("__LABELS__", labelJson, StringComparison.Ordinal);

    private static LayerStyleUpdateResult ToUpdateResult(string mapLibreJson)
    {
        var back = MapLibreToGeoServicesConverter.ConvertWithDowngrades(mapLibreJson, Polygons);
        return new LayerStyleUpdateResult(LayerStyleUpdateStatus.Updated, null, null, back.Downgrades);
    }

    private static TestMetadataV2GraphProvider BuildGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "parcels", spatial: new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon })
            .AddStorageBinding("b-1", "res-1", "public.parcels", storageLayerId: 101)
            .BuildProvider();
}
