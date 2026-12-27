// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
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
