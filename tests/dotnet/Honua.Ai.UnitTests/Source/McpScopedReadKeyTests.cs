// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// The least-privilege agent key the services skill recommends reads only the services it names.
[Protocol(TestProtocols.Mcp)]
public sealed class McpScopedReadKeyTests
{
    private const string GrantedService = "parcels";
    private const string OtherService = "roads";

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_ServiceScopedReadKey_ListsOnlyThatServicesLayers()
    {
        var response = await DispatchAsync(ListLayersTool.ToolName, "{}");

        response.Error.Should().BeNull();
        var layers = response.Result!.Value.GetProperty("structuredContent").GetProperty("layers").EnumerateArray()
            .Select(layer => layer.GetProperty("serviceName").GetString())
            .ToArray();
        layers.Should().Equal(GrantedService);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_KeyThatCanReadNoLayer_SaysItLacksReadAccess()
    {
        var response = await DispatchAsync(ListLayersTool.ToolName, "{}", ServiceScopedReadKey("missing"));

        response.Error.Should().BeNull();
        var output = response.Result!.Value.GetProperty("structuredContent");
        output.GetProperty("layerCount").GetInt32().Should().Be(0);
        output.GetProperty("accessNote").GetString().Should().Contain("cannot read any of them");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_KeyThatReadsSomeLayers_DoesNotDescribeTheOthers()
    {
        var response = await DispatchAsync(ListLayersTool.ToolName, "{}");

        response.Result!.Value.GetProperty("structuredContent").TryGetProperty("accessNote", out _).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayer_ServiceScopedReadKey_DescribesTheGrantedServicesLayer()
    {
        var response = await DispatchAsync(DescribeLayerTool.ToolName, DescribeArguments(GrantedService));

        response.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("fieldCount").GetInt32().Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task MapTools_ServiceScopedReadKey_RefuseAnotherServiceNamingIt()
    {
        var refusals = new[]
        {
            await DispatchAsync(DescribeLayerTool.ToolName, DescribeArguments(OtherService)),
            await DispatchAsync(QueryFeaturesTool.ToolName, $$"""{"serviceId":"svc-{{OtherService}}","serviceLayerIndex":0}"""),
            await DispatchAsync(RenderMapTool.ToolName, $$"""
                {"layers":[{"serviceId":"svc-{{OtherService}}","serviceLayerIndex":0}],"bbox":[-10,-10,10,10]}
                """),
        };

        foreach (var refusal in refusals)
        {
            RefusalMessage(refusal).Should().Contain($"service '{OtherService}'").And.NotContain("Process");
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task MapTools_BearerTokenWithoutReadScope_AreRefusedEvenWhenTheRoleCanRead()
    {
        var reader = BearerToken("honua.mcp.create");

        var describe = await DispatchAsync(DescribeLayerTool.ToolName, DescribeArguments(GrantedService), reader);
        var list = await DispatchAsync(ListLayersTool.ToolName, "{}", reader);

        RefusalMessage(describe).Should().Contain("scopes do not permit 'Read'");
        RefusalMessage(list).Should().Contain("scopes do not permit 'Discover'");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayer_BearerTokenWithReadScope_DescribesTheLayerItsRoleCanRead()
    {
        var response = await DispatchAsync(DescribeLayerTool.ToolName, DescribeArguments(GrantedService), BearerToken("honua.mcp.read"));

        response.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("fieldCount").GetInt32().Should().Be(2);
    }

    private static string RefusalMessage(McpJsonRpcResponse response)
    {
        if (response.Error is { } error)
        {
            return error.Message;
        }

        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.GetRawText());
        return result.GetProperty("structuredContent").GetProperty("message").GetString()!;
    }

    private static string DescribeArguments(string service)
        => $$"""{"serviceId":"svc-{{service}}","serviceLayerIndex":0,"includeRowCount":false}""";

    private static async Task<McpJsonRpcResponse> DispatchAsync(
        string toolName, string argumentsJson, ClaimsPrincipal? caller = null)
    {
        var surface = new McpDataAccessSurface(
            [
                new ListLayersTool(NullLogger<ListLayersTool>.Instance),
                new DescribeLayerTool(NullLogger<DescribeLayerTool>.Instance),
                new QueryFeaturesTool(NullLogger<QueryFeaturesTool>.Instance),
                new RenderMapTool(NullLogger<RenderMapTool>.Instance),
            ],
            [],
            NullLogger<McpDataAccessSurface>.Instance);
        await using var services = BuildServices();
        var context = new DefaultHttpContext { RequestServices = services, User = caller ?? ServiceScopedReadKey() };
        using var idDoc = JsonDocument.Parse("\"scoped-read\"");
        using var paramsDoc = JsonDocument.Parse($$"""{"name":"{{toolName}}","arguments":{{argumentsJson}}}""");
        return (await surface.DispatchAsync(context, new McpJsonRpcRequest
        {
            JsonRpc = "2.0",
            Id = idDoc.RootElement.Clone(),
            Method = "tools/call",
            Params = paramsDoc.RootElement.Clone(),
        }, CancellationToken.None))!;
    }

    private static ClaimsPrincipal ServiceScopedReadKey(string service = GrantedService) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "api-key:agent"),
            new Claim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole),
            new Claim("permission", $"read:{service}/*"),
        ],
        "ApiKey"));

    private static ClaimsPrincipal BearerToken(string scope) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "oauth-agent"),
            new Claim(ClaimTypes.Role, "reader"),
            new Claim(OperatorScopeCatalog.ScopeClaimType, scope),
        ],
        "Bearer"));

    private static ServiceProvider BuildServices()
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("local");
        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider());
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddOptions<RbacOptions>();
        services.AddSingleton(tenant);
        services.AddSingleton(Substitute.For<IFeatureReader>());
        services.AddSingleton(Substitute.For<IRasterMapRenderer>());
        services.AddSingleton(Substitute.For<ITemporaryFileService>());
        return services.BuildServiceProvider();
    }

    private static TestMetadataV2GraphProvider BuildGraphProvider()
    {
        var restricted = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["reader"] };
        var spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
            Bbox = new MetadataV2Bbox { West = -10, South = -10, East = 10, North = 10 },
        };
        var builder = new TestMetadataV2GraphBuilder();
        var storageLayerId = 40;
        foreach (var service in new[] { GrantedService, OtherService })
        {
            builder
                .AddResource(
                    $"res-{service}",
                    service,
                    spatial: spatial,
                    accessPolicy: restricted,
                    fields:
                    [
                        new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                    ])
                .AddStorageBinding($"bind-{service}", $"res-{service}", $"public.{service}", storageLayerId: ++storageLayerId)
                .AddService($"svc-{service}", service, accessPolicy: restricted)
                .AddPublication($"pub-{service}", $"svc-{service}", $"res-{service}", layerIndex: 0, storageBindingId: $"bind-{service}");
        }

        return builder.BuildProvider();
    }
}
