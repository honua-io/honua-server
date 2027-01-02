// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpStyleToolTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_RasterBeneathVector_RendersBothInOrder()
    {
        var graph = BuildMixedRasterVectorGraph();
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":1},{"serviceId":"{{ServiceId}}","serviceLayerIndex":0}], "bbox":[-10,-10,10,10] }""",
            new() { Renderer = renderer, GraphProvider = graph });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        captured.Should().ContainSingle();
        captured[0].ResolvedLayers!.Select(static layer => layer.LayerId)
            .Should().Equal(StorageLayerId + 1, StorageLayerId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_RasterAboveVector_IsRefusedBeforeRendering()
    {
        var graph = BuildMixedRasterVectorGraph();
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":0},{"serviceId":"{{ServiceId}}","serviceLayerIndex":1}], "bbox":[-10,-10,10,10] }""",
            new() { Renderer = renderer, GraphProvider = graph });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.ToString());
        result.ToString().Should().Contain("beneath vector feature layers");
        captured.Should().BeEmpty("a raster coverage above a vector layer cannot preserve the requested order");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_ZeroFeaturesAndOutOfRangeBbox_ReportsBlankAndCrsWarning()
    {
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = [137, 80, 78, 71, 13, 10, 26, 10],
                ContentType = "image/png",
                Width = 64,
                Height = 64,
                LayerFeatureCounts = [0]
            });

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[500000,500000,600000,600000], "bboxSrid":4326 }""",
            new() { Renderer = renderer });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("isBlank").GetBoolean().Should().BeTrue();
        structured.GetProperty("layers")[0].GetProperty("featureCount").GetInt32().Should().Be(0);
        var warnings = structured.GetProperty("warnings").EnumerateArray().Select(static w => w.GetString()).ToArray();
        warnings.Should().Contain(w => w != null && w.Contains("blank", StringComparison.OrdinalIgnoreCase));
        warnings.Should().Contain(w => w != null && w.Contains("wrong CRS", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_UnsupportedExpressionOperatorInHonouredProperty_ReportsUnsupportedConstruct()
    {
        const string rgbExpressionStyle = """
            {"version":8,"sources":{},"layers":[
              {"id":"parcels","type":"fill","source":"s","paint":{"fill-color":["rgb",["get","r"],0,0]}}
            ]}
            """;
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Preset() with { MapLibreStyleJson = rgbExpressionStyle } });
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[-10,-10,10,10] }""",
            new() { Catalog = catalog, Renderer = renderer });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        captured.Should().ContainSingle();
        var layer = result.GetProperty("structuredContent").GetProperty("layers")[0];
        layer.GetProperty("styleRendering").GetString().Should().Be(AppliedStyleRenderSupport.UnsupportedStyleConstruct);
        var constructs = layer.GetProperty("unsupportedStyleConstructs").EnumerateArray()
            .Select(item => item.GetString()).ToArray();
        constructs.Should().ContainSingle()
            .Which.Should().Contain("fill-color").And.Contain("'rgb'");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(MetadataV2GeometryType.Polygon, """{"layers":[{"id":"a","type":"fill","paint":{"fill-color":["interpolate",["linear"],["get","v"],0,"#f00",10,"#00f"]}}]}""", null)]
    [InlineData(MetadataV2GeometryType.LineString, """{"layers":[{"id":"l","type":"line","paint":{"line-width":["interpolate",["exponential",2],["zoom"],0,1,10,4],"line-dasharray":["literal",[2,1]]}}]}""", null)]
    [InlineData(MetadataV2GeometryType.Polygon, """{"layers":[{"id":"a","type":"fill","paint":{"fill-color":["interpolate",["cubic-bezier",0.42,0,0.58,1],["get","v"],0,"#f00",10,"#00f"]}}]}""", null)]
    [InlineData(MetadataV2GeometryType.Polygon, """{"layers":[{"id":"a","type":"fill","paint":{"fill-color":["match",["get","kind"],["road","building"],"#f00","#ccc"]}}]}""", null)]
    [InlineData(MetadataV2GeometryType.Polygon, """{"layers":[{"id":"a","type":"fill","paint":{"fill-color":["case",["==",["get","kind"],"a"],["rgba",255,0,0,0.5],"#00ff00"]}}]}""", "'rgba'")]
    [InlineData(MetadataV2GeometryType.Point, """{"layers":[{"id":"i","type":"symbol","layout":{"icon-image":["image","pin"]}}]}""", "'image'")]
    [InlineData(MetadataV2GeometryType.Polygon, """{"layers":[{"id":"a","type":"fill","filter":["!in","kind","a","b"],"paint":{"fill-color":"#f00"}}]}""", "'!in'")]
    [InlineData(MetadataV2GeometryType.Polygon, """{"layers":[{"id":"a","type":"fill","paint":{"fill-color":["interpolate",["unknown"],["get","v"],0,"#f00",10,"#00f"]}}]}""", "'unknown'")]
    [InlineData(MetadataV2GeometryType.LineString, """{"layers":[{"id":"l","type":"line","paint":{"line-dasharray":["step",["zoom"],["literal",[1,2]],10,["literal",[3,4]]]}}]}""", "'step'")]
    [Operation(Operations.Render)]
    public void AppliedStyleRenderSupport_ClassifiesExpressionOperators(
        MetadataV2GeometryType geometryType, string styleJson, string? expectedUnsupported)
    {
        var unsupported = AppliedStyleRenderSupport.FindUnsupportedConstructs(styleJson, geometryType);
        if (expectedUnsupported is null)
        {
            unsupported.Should().BeEmpty();
        }
        else
        {
            unsupported.Should().ContainSingle().Which.Should().Contain(expectedUnsupported);
        }
    }

    private static TestMetadataV2GraphProvider BuildMixedRasterVectorGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource(ResourceId, "Parcels Dataset", spatial: new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Polygon,
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
            })
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddResource("res-dem", "Elevation", type: MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("bind-dem", "res-dem", "raster.dem", storageLayerId: StorageLayerId + 1)
            .AddService(ServiceId, ServiceName)
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: 0, storageBindingId: "bind-parcels")
            .AddPublication("pub-dem", ServiceId, "res-dem", layerIndex: 1, storageBindingId: "bind-dem")
            .BuildProvider();
}
