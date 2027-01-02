// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Discovery;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpDiscoveryToolTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_resolve_entity")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ResolveEntity_MultiProtocolPublications_DeduplicatesLayerMatches()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "Parcels")
            .AddStorageBinding("bind-parcels", "res-parcels", "public.parcels", storageLayerId: 1)
            .AddService("svc-parcels", "Parcels")
            .AddPublication("pub-parcels-geoservices", "svc-parcels", "res-parcels", layerIndex: 0, storageBindingId: "bind-parcels")
            .AddPublication("pub-parcels-stac", "svc-parcels", "res-parcels", layerIndex: 0, storageBindingId: "bind-parcels")
            .BuildProvider();

        using var services = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton<IMetadataV2GraphProvider>(graph)
            .BuildServiceProvider();

        var response = await BuildSurface().DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("resolve-dedup", ResolveEntityTool.ToolName, """{"text":"parcels","entityType":"layer"}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("matchCount").GetInt32().Should().Be(1);
        structured.GetProperty("matches").GetArrayLength().Should().Be(1);
    }
}
