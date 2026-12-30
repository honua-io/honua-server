// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Provenance;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using NSubstitute;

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

    [UnitTheory]
    [InlineData("""{"type":"Point","coordinates":[1.50,2,9]}""", "esriGeometryPoint", """{"x":1.50,"y":2}""")]
    [InlineData("""{"type":"Point","coordinates":[]}""", "esriGeometryPoint", """{"x":null,"y":null}""")]
    [InlineData("""{"type":"MultiPoint","coordinates":[[1,2],[3,4]]}""", "esriGeometryMultipoint", """{"points":[[1,2],[3,4]]}""")]
    [InlineData("""{"type":"LineString","coordinates":[[1,2,9],[3,4,9]]}""", "esriGeometryPolyline", """{"paths":[[[1,2],[3,4]]]}""")]
    [InlineData("""{"type":"MultiLineString","coordinates":[[[1,2],[3,4]],[[5,6],[7,8]]]}""", "esriGeometryPolyline", """{"paths":[[[1,2],[3,4]],[[5,6],[7,8]]]}""")]
    [InlineData(
        """{"type":"Polygon","coordinates":[[[0,0],[9,0],[9,9],[0,0]],[[5,1],[6,2],[6,1],[5,1]]]}""",
        "esriGeometryPolygon",
        """{"rings":[[[0,0],[9,9],[9,0],[0,0]],[[5,1],[6,1],[6,2],[5,1]]]}""")]
    [InlineData(
        """{"type":"MultiPolygon","coordinates":[[[[0,0],[9,0],[9,9],[0,0]]],[[[20,0],[29,9],[29,0],[20,0]]]]}""",
        "esriGeometryPolygon",
        """{"rings":[[[0,0],[9,9],[9,0],[0,0]],[[20,0],[29,9],[29,0],[20,0]]]}""")]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_GeometryFilter_RecordsTheFilterInGeoServicesForm(
        string geoJson, string expectedType, string expectedGeometry)
    {
        var request = await RecordGeometryCountAsync(geoJson);

        var query = QueryHelpers.ParseQuery(request.GetProperty("query_canonical").GetString());
        query["geometry"].ToString().Should().Be(expectedGeometry);
        query["geometryType"].ToString().Should().Be(expectedType);
        query["inSR"].ToString().Should().Be("3857");
        query["spatialRel"].ToString().Should().Be("esriSpatialRelIntersects");
        query["returnCountOnly"].ToString().Should().Be("true");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_GeometryFilterOverQueryLimit_RecordsDigestInsteadOfUnfilteredQuery()
    {
        var positions = string.Join(',', Enumerable.Range(0, 1000).Select(static x => $"[{x},{x}]"));

        var request = await RecordGeometryCountAsync($$"""{"type":"LineString","coordinates":[{{positions}}]}""");

        request.TryGetProperty("query_canonical", out _).Should().BeFalse();
        request.GetProperty("query_canonical_sha256").GetString().Should().MatchRegex("^sha256:[0-9a-f]{64}$");
    }

    private static async Task<JsonElement> RecordGeometryCountAsync(string geoJson)
    {
        var geometryService = Substitute.For<IGeometryService>();
        geometryService.ConvertGeoJsonToWkb(Arg.Any<string?>(), Arg.Any<int?>()).Returns(new byte[] { 1 });
        var store = new InMemoryMcpProvenanceReceiptStore();
        using var services = BuildServices(new TestHostOptions
        {
            Reader = BuildStubReader(),
            Store = store,
            GeometryService = geometryService,
        });

        var response = await BuildSurface(store).DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "alice")),
            ToolCall("geometry", QueryFeaturesTool.ToolName, $$"""{"serviceId":"svc-parcels","serviceLayerIndex":0,"returnCountOnly":true,"geometrySrid":3857,"geometry":{{geoJson}} }"""),
            CancellationToken.None);

        ReadAndValidateEnvelope(response!);
        return response!.Result!.Value
            .GetProperty("structuredContent")
            .GetProperty(McpAnswerProvenanceConstants.PropertyName)
            .GetProperty("executed_requests")[0];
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
