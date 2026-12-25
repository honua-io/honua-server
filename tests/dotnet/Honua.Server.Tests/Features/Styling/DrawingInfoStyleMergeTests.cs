// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Component", "Styling")]
public sealed partial class DrawingInfoStyleMergeTests
{
    private const int StorageLayerId = 101;
    private const string ResourceId = "res-parcels";
    private const string CatalogStyleId = "catalog-parcels";
    private const string SourceId = "layer-101";
    private const string SourceLayer = "parcels";

    private const string RichPolygonStyle = """
        {
          "version": 8,
          "x-root": "keep-root",
          "glyphs": "https://fonts.example.test/{fontstack}/{range}.pbf",
          "metadata": { "x-meta": "keep-meta" },
          "sources": {
            "layer-101": {
              "type": "vector",
              "tiles": ["/tiles/101/{z}/{x}/{y}.mvt"],
              "x-source": "keep-source"
            }
          },
          "layers": [
            {
              "id": "parcels-fill",
              "type": "fill",
              "source": "layer-101",
              "source-layer": "parcels",
              "minzoom": 4,
              "maxzoom": 18,
              "filter": ["==", ["get", "active"], true],
              "x-layer": "keep-primary-layer",
              "paint": {
                "fill-color": "#336699",
                "fill-opacity": 0.75,
                "x-paint": "keep-primary-paint"
              },
              "layout": {
                "visibility": "visible",
                "x-layout": "keep-primary-layout"
              }
            },
            {
              "id": "parcels-outline",
              "type": "line",
              "source": "layer-101",
              "source-layer": "parcels",
              "minzoom": 6,
              "maxzoom": 20,
              "filter": ["==", ["get", "active"], true],
              "x-layer": "keep-outline-layer",
              "paint": {
                "line-color": "#112233",
                "line-width": 1.5,
                "x-paint": "keep-outline-paint"
              },
              "layout": {
                "visibility": "visible",
                "x-layout": "keep-outline-layout"
              }
            },
            {
              "id": "parcels-second-line",
              "type": "line",
              "source": "layer-101",
              "source-layer": "parcels",
              "minzoom": 10,
              "maxzoom": 22,
              "filter": ["==", ["get", "priority"], "high"],
              "x-layer": "keep-second-line",
              "paint": {
                "line-color": "#ff00ff",
                "line-width": 3,
                "x-paint": "keep-second-paint"
              },
              "layout": {
                "visibility": "visible",
                "x-layout": "keep-second-layout"
              }
            },
            {
              "id": "parcels-labels",
              "type": "symbol",
              "source": "layer-101",
              "source-layer": "parcels",
              "minzoom": 12,
              "maxzoom": 22,
              "filter": ["has", "label_name"],
              "x-layer": "keep-label-layer",
              "paint": {
                "text-color": "#000000",
                "x-paint": "keep-label-paint"
              },
              "layout": {
                "text-field": ["get", "label_name"],
                "x-layout": "keep-label-layout"
              }
            }
          ]
        }
        """;

    private const string UpdatedFillDrawingInfo = """
        {
          "renderer": {
            "type": "simple",
            "symbol": {
              "type": "esriSFS",
              "style": "esriSFSSolid",
              "color": [220, 40, 20, 255],
              "outline": {
                "type": "esriSLS",
                "style": "esriSLSSolid",
                "color": [10, 20, 30, 255],
                "width": 2.5
              }
            }
          }
        }
        """;

    [UnitTest]
    public async Task OgcLayerStyle_DrawingInfoSave_PreservesUnrelatedLayersZoomFilterAndUnknownMembers()
    {
        var layerCatalog = new InMemoryLayerStyleCatalog(RichPolygonStyle, version: 3);
        var styleService = new LayerStyleService(layerCatalog.Catalog, NullLogger<LayerStyleService>.Instance);
        var projection = new OgcStyleProjection(BuildGraph(), styleService, layerCatalog.Catalog, new GeoServicesStyleConverter());

        var result = await projection.UpdateStyleFromDrawingInfoAsync(
            ResourceId,
            UpdatedFillDrawingInfo,
            new OgcStyleWriteOptions { ExpectedVersion = 3 });

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        layerCatalog.LastConditionalVersion.Should().Be(3);
        layerCatalog.StoredVersion.Should().Be(4);
        AssertPreservedAndUpdated(layerCatalog.StoredMapLibreJson!, expectedPrimaryColor: "rgba(220,40,20,1)", expectedOutlineWidth: StyleUnitConversions.PointsToPixels(2.5));
    }

    [UnitTest]
    public async Task OgcLayerStyle_DrawingInfoSave_WithStaleExpectedVersion_FailsPreconditionAndLeavesStyleUntouched()
    {
        var layerCatalog = new InMemoryLayerStyleCatalog(RichPolygonStyle, version: 5);
        var styleService = new LayerStyleService(layerCatalog.Catalog, NullLogger<LayerStyleService>.Instance);
        var projection = new OgcStyleProjection(BuildGraph(), styleService, layerCatalog.Catalog, new GeoServicesStyleConverter());

        var result = await projection.UpdateStyleFromDrawingInfoAsync(
            ResourceId,
            UpdatedFillDrawingInfo,
            new OgcStyleWriteOptions { ExpectedVersion = 4 });

        result.Status.Should().Be(OgcStyleUpdateStatus.PreconditionFailed);
        layerCatalog.StoredMapLibreJson.Should().Be(RichPolygonStyle);
    }

    [UnitTest]
    public async Task OgcCatalogStyle_DrawingInfoSave_PreservesUnrelatedLayersZoomFilterAndUnknownMembers()
    {
        var layerCatalog = Substitute.For<ILayerStyleCatalog>();
        var catalog = new InMemoryCatalogStyleStore(CatalogStyleId, RichPolygonStyle, version: 2);
        var styleService = new LayerStyleService(layerCatalog, NullLogger<LayerStyleService>.Instance);
        var projection = new OgcStyleProjection(BuildGraph(), styleService, layerCatalog, new GeoServicesStyleConverter(), catalog.Catalog);

        var result = await projection.UpdateStyleFromDrawingInfoAsync(
            CatalogStyleId,
            UpdatedFillDrawingInfo,
            new OgcStyleWriteOptions { ExpectedVersion = 2 });

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        catalog.LastExpectedVersion.Should().Be(2);
        catalog.StoredVersion.Should().Be(3);
        AssertPreservedAndUpdated(catalog.StoredMapLibreJson, expectedPrimaryColor: "rgba(220,40,20,1)", expectedOutlineWidth: StyleUnitConversions.PointsToPixels(2.5));
    }

    [UnitTest]
    public async Task AdminLayerStyleService_DrawingInfoSave_PreservesUnrelatedLayersZoomFilterAndUnknownMembers()
    {
        var layerCatalog = new InMemoryLayerStyleCatalog(RichPolygonStyle, version: 1);
        var service = new LayerStyleService(layerCatalog.Catalog, NullLogger<LayerStyleService>.Instance);
        using var drawingInfoDoc = JsonDocument.Parse(UpdatedFillDrawingInfo);

        var result = await service.UpdateStyleAsync(
            BuildResource(),
            StorageLayerId,
            mapLibreStyle: null,
            drawingInfo: drawingInfoDoc.RootElement.Clone());

        result.Status.Should().Be(LayerStyleUpdateStatus.Updated);
        AssertPreservedAndUpdated(layerCatalog.StoredMapLibreJson!, expectedPrimaryColor: "rgba(220,40,20,1)", expectedOutlineWidth: StyleUnitConversions.PointsToPixels(2.5));
    }

    [UnitTest]
    public void Merge_UnchangedServedDrawingInfo_LeavesStoredStyleUnchangedForAllThreeRendererTypes()
    {
        var descriptor = new StyleLayerDescriptor(StorageLayerId, SourceLayer, MetadataV2GeometryType.Polygon);
        string[] styles =
        [
            RichPolygonStyle,
            """
            {"version":8,"x-root":"u","sources":{"s":{"type":"vector","x-s":1}},"layers":[
              {"id":"u-fill","type":"fill","source":"s","source-layer":"parcels","minzoom":3,"filter":["has","kind"],"x-l":2,
               "paint":{"fill-color":["match",["to-string",["get","kind"]],"a","#ff0000","b","#00ff00","#888888"],"x-p":3}}]}
            """,
            """
            {"version":8,"x-root":"c","sources":{"s":{"type":"vector","x-s":1}},"layers":[
              {"id":"c-fill","type":"fill","source":"s","source-layer":"parcels","maxzoom":15,"filter":[">",["get","val"],0],"x-l":2,
               "paint":{"fill-color":["step",["get","val"],"#eeeeee",10,"#ffaa00",50,"#ff0000"],"x-p":3}}]}
            """
        ];

        foreach (var existing in styles)
        {
            var servedDrawingInfo = MapLibreToGeoServicesConverter.Convert(existing, descriptor);
            using var doc = JsonDocument.Parse(servedDrawingInfo);
            var converted = GeoServicesToMapLibreConverter.Convert(doc.RootElement, descriptor).MapLibreStyleJson;

            var merged = DrawingInfoStyleMerger.Merge(new DrawingInfoStyleMergeRequest
            {
                ExistingMapLibreStyleJson = existing,
                ConvertedMapLibreStyleJson = converted,
                DrawingInfo = doc.RootElement,
                Layer = descriptor,
            });

            merged.Warnings.Should().BeEmpty();
            merged.MapLibreStyleJson.Should().Be(existing);
        }
    }

    [UnitTest]
    public async Task OgcLayerStyle_DrawingInfoWithSubmittedLabels_UpdatesLabelLayerAndPreservesUnknownMembers()
    {
        const string drawingInfoWithLabels = """
            {
              "renderer": {
                "type": "simple",
                "symbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [51, 102, 153, 191] }
              },
              "labelingInfo": [
                {
                  "labelExpressionInfo": { "expression": "$feature.display_name" },
                  "symbol": { "type": "esriTS", "color": [255, 0, 0, 255] }
                }
              ]
            }
            """;

        var layerCatalog = new InMemoryLayerStyleCatalog(RichPolygonStyle, version: 1);
        var styleService = new LayerStyleService(layerCatalog.Catalog, NullLogger<LayerStyleService>.Instance);
        var projection = new OgcStyleProjection(BuildGraph(), styleService, layerCatalog.Catalog, new GeoServicesStyleConverter());

        var result = await projection.UpdateStyleFromDrawingInfoAsync(ResourceId, drawingInfoWithLabels, new OgcStyleWriteOptions());

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        var root = JsonNode.Parse(layerCatalog.StoredMapLibreJson!)!.AsObject();
        var layers = root["layers"]!.AsArray();
        layers.Select(l => l!["id"]!.GetValue<string>()).Should().Equal("parcels-fill", "parcels-second-line", "parcels-labels");
        var labelLayer = layers[2]!.AsObject();
        labelLayer["id"]!.GetValue<string>().Should().Be("parcels-labels");
        labelLayer["x-layer"]!.GetValue<string>().Should().Be("keep-label-layer");
        labelLayer["paint"]!["x-paint"]!.GetValue<string>().Should().Be("keep-label-paint");
        labelLayer["layout"]!["x-layout"]!.GetValue<string>().Should().Be("keep-label-layout");
        labelLayer["layout"]!["text-field"]!.ToJsonString().Should().Contain("display_name");
        labelLayer["paint"]!["text-color"]!.GetValue<string>().Should().Be("rgba(255,0,0,1)");
    }

    [UnitTest]
    public async Task OgcLayerStyle_StrictMode_RefusesUnmergeableMultipleFilteredPrimaryLayers()
    {
        const string multiFilteredStyle = """
            {
              "version": 8,
              "sources": { "s": { "type": "vector" } },
              "layers": [
                { "id": "a", "type": "fill", "source": "s", "source-layer": "parcels", "filter": ["==", ["get", "kind"], "a"], "paint": { "fill-color": "#ff0000" } },
                { "id": "b", "type": "fill", "source": "s", "source-layer": "parcels", "filter": ["==", ["get", "kind"], "b"], "paint": { "fill-color": "#00ff00" } }
              ]
            }
            """;
        var layerCatalog = new InMemoryLayerStyleCatalog(multiFilteredStyle, version: 1);
        var styleService = new LayerStyleService(layerCatalog.Catalog, NullLogger<LayerStyleService>.Instance);
        var projection = new OgcStyleProjection(BuildGraph(), styleService, layerCatalog.Catalog, new GeoServicesStyleConverter());

        var result = await projection.UpdateStyleFromDrawingInfoAsync(
            ResourceId,
            UpdatedFillDrawingInfo,
            new OgcStyleWriteOptions { Strict = true });

        result.Status.Should().Be(OgcStyleUpdateStatus.Invalid);
        string.Join(" | ", result.UnsupportedSymbolizers!).Should().Contain("style-merge-filtered-layers");
        layerCatalog.StoredMapLibreJson.Should().Be(multiFilteredStyle);
    }

    [UnitTest]
    public async Task OgcLayerStyle_OutlineBeforePrimaryRemovedWithLabels_UpdatesLabelWithoutThrowing()
    {
        const string outlineFirstStyle = """
            {"version":8,"sources":{"s":{"type":"vector"}},"layers":[
              {"id":"out","type":"line","source":"s","source-layer":"parcels","paint":{"line-color":"#111111","line-width":1}},
              {"id":"fill","type":"fill","source":"s","source-layer":"parcels","paint":{"fill-color":"#336699"}},
              {"id":"lbl","type":"symbol","source":"s","source-layer":"parcels","layout":{"text-field":["get","old_name"]}}]}
            """;
        const string dropOutlineAddLabel = """
            {"renderer":{"type":"simple","symbol":{"type":"esriSFS","style":"esriSFSSolid","color":[10,20,30,255]}},
             "labelingInfo":[{"labelExpressionInfo":{"expression":"$feature.new_name"},"symbol":{"type":"esriTS","color":[0,0,0,255]}}]}
            """;
        var layerCatalog = new InMemoryLayerStyleCatalog(outlineFirstStyle, version: 1);
        var styleService = new LayerStyleService(layerCatalog.Catalog, NullLogger<LayerStyleService>.Instance);
        var projection = new OgcStyleProjection(BuildGraph(), styleService, layerCatalog.Catalog, new GeoServicesStyleConverter());

        var result = await projection.UpdateStyleFromDrawingInfoAsync(ResourceId, dropOutlineAddLabel, new OgcStyleWriteOptions());

        result.Status.Should().Be(OgcStyleUpdateStatus.Updated);
        var layers = JsonNode.Parse(layerCatalog.StoredMapLibreJson!)!["layers"]!.AsArray();
        layers.Select(l => l!["id"]!.GetValue<string>()).Should().Equal("fill", "lbl");
        layers[0]!["paint"]!["fill-color"]!.GetValue<string>().Should().Be("rgba(10,20,30,1)");
        layers[1]!["layout"]!["text-field"]!.ToJsonString().Should().Contain("new_name");
    }

    private static void AssertPreservedAndUpdated(string storedJson, string expectedPrimaryColor, double expectedOutlineWidth)
    {
        var root = JsonNode.Parse(storedJson)!.AsObject();
        root["x-root"]!.GetValue<string>().Should().Be("keep-root");
        root["metadata"]!["x-meta"]!.GetValue<string>().Should().Be("keep-meta");
        root["sources"]![SourceId]!["x-source"]!.GetValue<string>().Should().Be("keep-source");

        var layers = root["layers"]!.AsArray();
        layers.Should().HaveCount(4);

        var primary = layers[0]!.AsObject();
        primary["id"]!.GetValue<string>().Should().Be("parcels-fill");
        primary["source"]!.GetValue<string>().Should().Be(SourceId);
        primary["minzoom"]!.GetValue<double>().Should().Be(4);
        primary["maxzoom"]!.GetValue<double>().Should().Be(18);
        primary["filter"]!.ToJsonString().Should().Be("""["==",["get","active"],true]""");
        primary["x-layer"]!.GetValue<string>().Should().Be("keep-primary-layer");
        primary["paint"]!["fill-color"]!.GetValue<string>().Should().Be(expectedPrimaryColor);
        primary["paint"]!["x-paint"]!.GetValue<string>().Should().Be("keep-primary-paint");
        primary["layout"]!["x-layout"]!.GetValue<string>().Should().Be("keep-primary-layout");

        var outline = layers[1]!.AsObject();
        outline["id"]!.GetValue<string>().Should().Be("parcels-outline");
        outline["minzoom"]!.GetValue<double>().Should().Be(6);
        outline["x-layer"]!.GetValue<string>().Should().Be("keep-outline-layer");
        outline["paint"]!["line-width"]!.GetValue<double>().Should().Be(expectedOutlineWidth);
        outline["paint"]!["x-paint"]!.GetValue<string>().Should().Be("keep-outline-paint");
        outline["layout"]!["x-layout"]!.GetValue<string>().Should().Be("keep-outline-layout");

        AssertPreservedSecondaryLayers(layers);
    }

    private static void AssertPreservedSecondaryLayers(JsonArray layers)
    {
        var secondLine = layers[2]!.AsObject();
        secondLine["id"]!.GetValue<string>().Should().Be("parcels-second-line");
        secondLine["x-layer"]!.GetValue<string>().Should().Be("keep-second-line");
        secondLine["paint"]!["line-color"]!.GetValue<string>().Should().Be("#ff00ff");
        secondLine["paint"]!["x-paint"]!.GetValue<string>().Should().Be("keep-second-paint");
        secondLine["layout"]!["x-layout"]!.GetValue<string>().Should().Be("keep-second-layout");

        var label = layers[3]!.AsObject();
        label["id"]!.GetValue<string>().Should().Be("parcels-labels");
        label["x-layer"]!.GetValue<string>().Should().Be("keep-label-layer");
        label["paint"]!["text-color"]!.GetValue<string>().Should().Be("#000000");
        label["paint"]!["x-paint"]!.GetValue<string>().Should().Be("keep-label-paint");
        label["layout"]!["x-layout"]!.GetValue<string>().Should().Be("keep-label-layout");
    }

    private static MetadataV2Object BuildResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = ResourceId, Name = SourceLayer },
        Type = MetadataV2ObjectType.FeatureDataset,
        Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon },
    };

    private static TestMetadataV2GraphProvider BuildGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource(ResourceId, SourceLayer, spatial: new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Polygon })
            .AddStorageBinding("binding-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .BuildProvider();

}
