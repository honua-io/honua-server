// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpMapToolTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayer_RowCountFailure_LogsWarningWithExceptionAndLayerIdentity()
    {
        var failure = new InvalidOperationException("database count timed out");
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(failure);
        var logger = new CapturingLogger<DescribeLayerTool>();
        var surface = new McpDataAccessSurface(
            [new DescribeLayerTool(logger)],
            [],
            NullLogger<McpDataAccessSurface>.Instance);

        using var services = BuildServices(reader: reader);
        var response = await surface.DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("describe-fail", DescribeLayerTool.ToolName,
                $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"includeRowCount":true}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.TryGetProperty("rowCount", out var rowCount).Should().BeTrue();
        rowCount.ValueKind.Should().Be(JsonValueKind.Null);

        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning
            && ReferenceEquals(entry.Exception, failure)
            && entry.Message.Contains(ServiceId, StringComparison.Ordinal)
            && entry.Message.Contains(LayerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/list")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public void RenderMap_Descriptor_IncludesSupportedSymbolIconImageLayers()
    {
        var descriptor = new RenderMapTool(NullLogger<RenderMapTool>.Instance).Describe();

        descriptor.Description.Should().Contain("symbol");
        descriptor.Description.Should().Contain("icon-image");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RenderMap_EmptyRasterOnlyLayer_ReturnsNonRetryableNotFound()
    {
        var rasterGraph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-raster",
                "Elevation",
                spatial: new MetadataV2ObjectSpatial
                {
                    GeometryType = MetadataV2GeometryType.None,
                    SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
                    Bbox = new MetadataV2Bbox { West = -10, South = -10, East = 10, North = 10 }
                })
            .AddStorageBinding("bind-raster", "res-raster", "public.elevation", storageLayerId: 77)
            .AddService("svc-raster", "Elevation")
            .AddPublication("pub-raster", "svc-raster", "res-raster", layerIndex: 0, storageBindingId: "bind-raster")
            .BuildProvider();

        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = [], ContentType = "image/png", Width = 256, Height = 256 });

        using var services = BuildServices(renderer: renderer, graphProvider: rasterGraph);
        var response = await BuildSurface().DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("render-empty-raster", RenderMapTool.ToolName,
                """{"layers":[{"serviceId":"svc-raster","serviceLayerIndex":0}],"bbox":[20,20,30,30]}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be(McpErrorMapper.Codes.NotFound);
        var isRetryable = structured.TryGetProperty("retryable", out var retryable) && retryable.ValueKind == JsonValueKind.True;
        isRetryable.Should().BeFalse("empty raster coverage is not a transient dependency outage");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RenderMap_NullLayerEntry_ReturnsInvalidArgument()
    {
        using var services = BuildServices();
        var response = await BuildSurface().DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("render-null-layer", RenderMapTool.ToolName,
                """{"layers":[null],"bbox":[-10,-10,10,10]}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("structuredContent").GetProperty("code").GetString()
            .Should().Be(McpErrorMapper.Codes.InvalidArgument);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
