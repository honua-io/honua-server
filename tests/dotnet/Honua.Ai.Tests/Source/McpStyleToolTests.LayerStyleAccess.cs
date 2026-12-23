// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// A style that is a layer's own style carries that layer's read policy, whichever tool reaches it.
public sealed partial class McpStyleToolTests
{
    private const string RestrictedStyleId = "res-restricted";
    private const int RestrictedStorageLayerId = 43;
    private const string PreviousLayerStyleJson = """{"version":8,"sources":{},"layers":[{"id":"old","type":"fill"}]}""";
    private const int CurrentLayerStyleVersion = 7;

    private static TestMetadataV2GraphProvider GraphWithRestrictedLayer() => new TestMetadataV2GraphBuilder()
        .AddResource(ResourceId, "Parcels Dataset")
        .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
        .AddResource(RestrictedStyleId, "Restricted Parcels",
            accessPolicy: new AccessPolicy { AllowedRoles = ["parcel-auditor"] })
        .AddStorageBinding("bind-restricted", "res-restricted", "public.restricted", storageLayerId: RestrictedStorageLayerId)
        .AddService(ServiceId, ServiceName)
        .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: LayerIndex, storageBindingId: "bind-parcels")
        .AddPublication("pub-restricted", ServiceId, "res-restricted", layerIndex: 1, storageBindingId: "bind-restricted")
        .BuildProvider();

    private static IOgcStyleProjection StylesWithRestrictedLayerStyle()
    {
        var projection = OgcStylesSource();
        projection.ListStylesAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new OgcStyleSummary(OgcListedStyleId, "Field points"),
            new OgcStyleSummary(LayerStyleId, "Parcels"),
            new OgcStyleSummary(RestrictedStyleId, "Restricted parcels"),
        });
        projection.GetStyleMetadataAsync(RestrictedStyleId, Arg.Any<CancellationToken>())
            .Returns(new OgcStyleMetadata(RestrictedStyleId, "Restricted parcels", null, [], null, "2"));
        projection.GetPublishedStylesheetAsync(RestrictedStyleId, Arg.Any<OgcStyleEncoding>(), Arg.Any<CancellationToken>())
            .Returns(new OgcStylesheet(OgcListedStyleJson, "application/vnd.mapbox.style+json", OgcStyleEncoding.GlStyle));
        return projection;
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_NoArguments_OmitsTheStyleOfALayerTheCallerCannotRead()
    {
        var response = await DispatchAsync(GetStyleTool.ToolName, "{}",
            new()
            {
                Catalog = EmptyStyleCatalog(),
                Projection = StylesWithRestrictedLayerStyle(),
                GraphProvider = GraphWithRestrictedLayer(),
            });

        response!.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("styles").EnumerateArray()
            .Select(style => style.GetProperty("styleId").GetString())
            .Should().BeEquivalentTo(OgcListedStyleId, LayerStyleId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_StyleOfALayerTheCallerCannotRead_IsNotServed()
    {
        var projection = StylesWithRestrictedLayerStyle();

        var response = await DispatchAsync(GetStyleTool.ToolName,
            $$"""{ "styleId": "{{RestrictedStyleId}}", "includeStylesheet": true }""",
            new() { Catalog = EmptyStyleCatalog(), Projection = projection, GraphProvider = GraphWithRestrictedLayer() });

        response!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        await projection.DidNotReceiveWithAnyArgs().GetPublishedStylesheetAsync(default!, default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_StyleOfALayerTheCallerCannotRead_IsRefusedWithoutNamingIt()
    {
        var projection = StylesWithRestrictedLayerStyle();

        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{RestrictedStyleId}}" }""",
            new() { Catalog = EmptyStyleCatalog(), Projection = projection, GraphProvider = GraphWithRestrictedLayer() });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var text = result.GetProperty("content")[1].GetProperty("text").GetString()!;
        text.Should().Contain("Unknown style preset").And.Contain(OgcListedStyleId);
        text.Should().Contain($"Valid presets: {OgcListedStyleId}, {LayerStyleId}.");
        await projection.DidNotReceiveWithAnyArgs().GetPublishedStylesheetAsync(default!, default, default);
        await projection.DidNotReceiveWithAnyArgs().UpdateLayerStyleAsync(default!, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task SubmitAsync_StyleWrittenAsTheLayerStyle_WritesByStorageLayerIdAtTheCurrentVersionAndRecordsThePreviousStyle()
    {
        var projection = OgcStylesSource();
        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider())
            .AddSingleton(EmptyStyleCatalog())
            .AddSingleton(projection)
            .AddSingleton(Substitute.For<IMetadataV2StyleGraphSync>())
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        var executor = new StylePresetExecutor(services);
        var request = await executor.PrepareAsync(new OperationRequest
        {
            OperationId = StylePresetOperation.OperationId,
            Parameters = new Dictionary<string, string?>
            {
                ["serviceId"] = ServiceId,
                ["serviceLayerIndex"] = "0",
                ["styleId"] = OgcListedStyleId,
            },
        }, new OperationPolicyContext());

        var handle = await executor.SubmitAsync(request, new OperationPolicyContext());

        await projection.Received(1).UpdateLayerStyleAsync(
            Arg.Is<OgcLayerStyleWrite>(write => write.StorageLayerId == StorageLayerId
                && write.MapLibreStyleJson == OgcListedStyleJson
                && write.Options.ExpectedVersion == CurrentLayerStyleVersion),
            Arg.Any<CancellationToken>());
        await projection.DidNotReceiveWithAnyArgs().UpdateStyleAsync(default!, default!, default!, default);
        handle.Result!.Details["previousStyleVersion"].Should().Be("7");
        handle.Result.Details["previousMapLibreStyleJson"].Should().Be(PreviousLayerStyleJson);
    }
}
