// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpAnswerProvenanceHttpReplayTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_GeometryFilter_ReplayedRequestReturnsTheSameFilteredCount()
    {
        using var alice = CreateClient(new TestCaller("alice", "public", ReaderRole));
        const string triangle = """{"type":"Polygon","coordinates":[[[-123,37],[-121.5,37],[-123,38.4],[-123,37]]]}""";

        var all = await CountFeaturesAsync(alice, "\"where\":\"1=1\"");
        var filtered = await CountFeaturesAsync(alice, $"\"geometry\":{triangle}");

        var filteredCount = ReadCount(filtered);
        filteredCount.Should().BePositive().And.BeLessThan(ReadCount(all), "the triangle must exclude some features");
        var recorded = ValidateEnvelopeAgainstSchema(filtered).ExecutedRequests[0];
        using var replayed = await AssertReplayJsonRequestSucceedsAsync(alice, recorded, "count");
        replayed.RootElement.GetProperty("count").GetInt64().Should().Be(filteredCount);
    }

    private static Task<JsonElement> CountFeaturesAsync(HttpClient client, string filterProperty)
        => CallMcpToolAsync(
            client,
            QueryFeaturesTool.ToolName,
            $"{{\"serviceId\":\"{ServiceId}\",\"serviceLayerIndex\":{LayerIndex},\"returnCountOnly\":true,{filterProperty}}}");

    private static long ReadCount(JsonElement toolResult)
        => toolResult.GetProperty("structuredContent").GetProperty("count").GetInt64();
}
