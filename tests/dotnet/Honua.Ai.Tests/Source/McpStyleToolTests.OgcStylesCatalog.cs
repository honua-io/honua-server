// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpStyleToolTests
{
    private const string OgcListedStyleId = "fp1_pts";
    private const string LayerStyleId = "Parcels Dataset";
    private const string OgcListedStyleJson = """{"version":8,"sources":{},"layers":[{"id":"pts","type":"circle"}]}""";

    private static IOgcStyleProjection OgcStylesSource()
    {
        var projection = Substitute.For<IOgcStyleProjection>();
        projection.ListStylesAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { new OgcStyleSummary(OgcListedStyleId, "Field points"), new OgcStyleSummary(LayerStyleId, "Parcels") });
        projection.GetStyleMetadataAsync(OgcListedStyleId, Arg.Any<CancellationToken>())
            .Returns(new OgcStyleMetadata(OgcListedStyleId, "Field points", null, [], null, "4"));
        projection.GetStyleMetadataAsync(LayerStyleId, Arg.Any<CancellationToken>())
            .Returns(new OgcStyleMetadata(LayerStyleId, "Parcels", null, [], null, null));
        projection.GetPublishedStylesheetAsync(OgcListedStyleId, OgcStyleEncoding.MapboxStyle, Arg.Any<CancellationToken>())
            .Returns(new OgcStylesheet(OgcListedStyleJson, "application/vnd.mapbox.style+json", OgcStyleEncoding.MapboxStyle));
        projection.GetLayerStyleRevisionAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new OgcLayerStyleRevision(CurrentLayerStyleVersion, PreviousLayerStyleJson));
        projection.UpdateLayerStyleAsync(
                Arg.Is<OgcLayerStyleWrite>(write => write.StorageLayerId == StorageLayerId), Arg.Any<CancellationToken>())
            .Returns(new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null) { StorageLayerId = StorageLayerId });
        return projection;
    }

    private static IStyleCatalog EmptyStyleCatalog()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.ListStylesAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<StyleCatalogRecord>());
        catalog.GetStylesForLayerAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<StyleCatalogRecord>());
        return catalog;
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_NoArguments_ListsTheStylesOgcStylesServes()
    {
        var response = await DispatchAsync(GetStyleTool.ToolName, "{}", new() { Catalog = EmptyStyleCatalog(), Projection = OgcStylesSource() });

        response!.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("styles").EnumerateArray()
            .Select(style => style.GetProperty("styleId").GetString())
            .Should().BeEquivalentTo(OgcListedStyleId, LayerStyleId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_ByStyleIdListedByOgcStyles_ResolvesIt()
    {
        var response = await DispatchAsync(
            GetStyleTool.ToolName, $$"""{ "styleId": "{{OgcListedStyleId}}" }""",
            new() { Catalog = EmptyStyleCatalog(), Projection = OgcStylesSource() });

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("styleId").GetString().Should().Be(OgcListedStyleId);
        structured.GetProperty("styleVersion").GetInt32().Should().Be(4);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_ByLayerWithNoBoundCatalogStyle_ResolvesTheLayerDefaultStyle()
    {
        var response = await DispatchAsync(
            GetStyleTool.ToolName, $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}} }""",
            new() { Catalog = EmptyStyleCatalog(), Projection = OgcStylesSource() });

        response!.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("styleId").GetString()
            .Should().Be(LayerStyleId);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_DryRunWithStyleListedByOgcStyles_IsAccepted()
    {
        var projection = OgcStylesSource();

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{OgcListedStyleId}}", "dryRun": true }""",
            new() { Catalog = EmptyStyleCatalog(), Projection = projection });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("styleId").GetString().Should().Be(OgcListedStyleId, result.ToString());
        structured.GetProperty("applied").GetBoolean().Should().BeFalse();
        await projection.DidNotReceiveWithAnyArgs().UpdateLayerStyleAsync(default!, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_StyleListedByOgcStylesOnly_WritesItAsTheLayerStyle()
    {
        var projection = OgcStylesSource();

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{OgcListedStyleId}}" }""",
            new() { Catalog = EmptyStyleCatalog(), Projection = projection });

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("styleId").GetString().Should().Be(OgcListedStyleId, response.Result.Value.ToString());
        structured.GetProperty("applied").GetBoolean().Should().BeTrue();
        await projection.Received(1).UpdateLayerStyleAsync(
            Arg.Is<OgcLayerStyleWrite>(write => write.StorageLayerId == StorageLayerId && write.MapLibreStyleJson == OgcListedStyleJson),
            Arg.Any<CancellationToken>());
    }
}
