// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Provenance;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpProvenanceReplayTests
{
    private static readonly byte[] RenderedImage = [0x89, 0x50, 0x4E, 0x47];

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public void RecordRenderMap_LayersFromTwoServices_RecordsOnePartialRequestPerService()
    {
        var requests = RecordRender(
            new McpRenderedLayer { ServiceId = "svc-a", ServiceLayerIndex = 0 },
            new McpRenderedLayer { ServiceId = "svc-b", ServiceLayerIndex = 2 },
            new McpRenderedLayer { ServiceId = "SVC-A", ServiceLayerIndex = 3 });

        requests.Should().HaveCount(2);
        requests[0].Path.Should().Be("/rest/services/alpha/MapServer/export");
        requests[0].QueryCanonical.Should().Contain("layers=show%3A0%2C3&");
        requests[1].Path.Should().Be("/rest/services/beta/MapServer/export");
        requests[1].QueryCanonical.Should().Contain("layers=show%3A2&");
        requests.Should().OnlyContain(request =>
            request.ResponseSha256 == McpCanonicalDigest.ComputeBytes(RenderedImage));
        requests.Select(IsMarkedPartial).Should().Equal(true, true);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public void RecordRenderMap_LayersFromOneService_RecordsOneCompleteRequest()
    {
        var requests = RecordRender(
            new McpRenderedLayer { ServiceId = "svc-a", ServiceLayerIndex = 0 },
            new McpRenderedLayer { ServiceId = "svc-a", ServiceLayerIndex = 3 });

        requests.Should().ContainSingle();
        requests[0].QueryCanonical.Should().Contain("layers=show%3A0%2C3&");
        IsMarkedPartial(requests[0]).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public void RecordRenderMap_GeographicBbox_RecordsTheRenderedImageReference()
    {
        var requests = RecordRender(new McpRenderedLayer { ServiceId = "svc-a", ServiceLayerIndex = 0 });

        requests.Should().ContainSingle();
        requests[0].QueryCanonical!.Split('&').Should().Contain("bboxSR=4326").And.Contain("imageSR=4326");
    }

    private static bool IsMarkedPartial(McpReplayableRequest request)
        => JsonSerializer.SerializeToElement(request).TryGetProperty("partial_response", out var partial)
            && partial.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<McpReplayableRequest> RecordRender(params McpRenderedLayer[] layers)
    {
        var graph = new MetadataV2Graph
        {
            Revision = 4,
            Services = [RenderService("svc-a", "alpha"), RenderService("svc-b", "beta")],
        };
        var httpContext = new DefaultHttpContext();
        using var scope = McpProvenanceScope.Begin(httpContext);

        McpToolProvenanceRecorder.RecordRenderMap(
            httpContext,
            new RenderProvenanceContext
            {
                Snapshot = new MetadataV2GraphSnapshot(graph, "etag-4", DateTimeOffset.UtcNow),
                RenderedLayers = layers,
                Bbox = [-157, 20, -156, 21],
                BboxSrid = 4326,
                Width = 256,
                Height = 256,
                Transparent = false,
            },
            RenderedImage);

        return scope.ExecutedRequests;
    }

    private static MetadataV2Service RenderService(string id, string name) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name, Tenant = "tenant-a" },
        Protocols = [ServiceProtocols.MapServer],
    };
}
