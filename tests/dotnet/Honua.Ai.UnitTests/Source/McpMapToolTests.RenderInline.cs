// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpMapToolTests
{
    private const int McpViewLimitBytes = 131072;

    [UnitTheory]
    [InlineData(900, 1000)]
    [InlineData(MapToolSchemas.MaxInlineBytesCeiling, 1048576)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_Base64OverInlineLimit_ReturnsArtifactReference(int pngByteCount, int maxInlineBytes)
    {
        var response = await RenderWithInlineLimitAsync(new byte[pngByteCount], maxInlineBytes);

        ShouldBeArtifactReference(response);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_EscapedBase64OverResultBudget_ReturnsArtifactReference()
    {
        byte[] encodesToFourPlusSigns = [0xFB, 0xEF, 0xBE];
        var png = Enumerable.Range(0, 30000).Select(index => encodesToFourPlusSigns[index % 3]).ToArray();

        var inlineRequested = await RenderWithInlineLimitAsync(png, 1048576);
        var byDefault = await RenderWithInlineLimitAsync(png, 0);

        ShouldBeArtifactReference(inlineRequested);
        byDefault.Result!.Value.GetProperty("content")[0].GetProperty("text").GetString()
            .Should().Contain("too large to inline").And.NotContain("Pass maxInlineBytes");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_LargestInlineImage_StaysUnderViewLimit()
    {
        var rawBytesAtCeiling = MapToolSchemas.MaxInlineBytesCeiling / 4 * 3;

        var response = await RenderWithInlineLimitAsync(new byte[rawBytesAtCeiling], 1048576);

        response.Result!.Value.GetProperty("structuredContent").GetProperty("image").GetProperty("inlined").GetBoolean().Should().BeTrue();
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(response, McpJsonContext.Default.McpJsonRpcResponse))
            .Should().BeLessThan(McpViewLimitBytes);
    }

    private async Task<McpJsonRpcResponse> RenderWithInlineLimitAsync(byte[] png, int maxInlineBytes)
    {
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = png, ContentType = "image/png", Width = 256, Height = 256 });

        var response = await BuildSurface().DispatchAsync(
            AuthenticatedContext(BuildServices(renderer: renderer, temporaryFileService: BuildTemporaryFileService())),
            ToolCall("render-inline-limit", RenderMapTool.ToolName, $$"""
                {
                  "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}],
                  "bbox":[-10,-10,10,10],
                  "maxInlineBytes":{{maxInlineBytes}}
                }
                """),
            CancellationToken.None);
        return response!;
    }

    private static void ShouldBeArtifactReference(McpJsonRpcResponse response)
    {
        var result = response.Result!.Value;
        result.GetProperty("structuredContent").GetProperty("image").GetProperty("inlined").GetBoolean().Should().BeFalse();
        result.GetProperty("content").EnumerateArray()
            .Should().NotContain(block => block.GetProperty("type").GetString() == "image");
    }
}
