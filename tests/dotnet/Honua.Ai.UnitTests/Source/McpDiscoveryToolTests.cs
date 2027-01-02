// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Security.Claims;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Discovery;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed partial class McpDiscoveryToolTests
{
    private readonly IGeoprocessingJobService _jobService = Substitute.For<IGeoprocessingJobService>();

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_resolve_entity")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ResolveEntity_RanksMatchingLayerByName()
    {
        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("resolve-1", ResolveEntityTool.ToolName, """{"text":"parcels"}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();

        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("query").GetString().Should().Be("parcels");
        structured.GetProperty("matchCount").GetInt32().Should().BeGreaterThan(0);

        var matches = structured.GetProperty("matches").EnumerateArray().ToArray();
        var top = matches[0];
        top.GetProperty("serviceId").GetString().Should().Be("svc-parcels");
        structured.GetProperty("returnedCount").GetInt32().Should().Be(matches.Length);
        structured.GetProperty("truncated").GetBoolean().Should().BeFalse();
        // The exact-name layer match must outrank the unrelated "Roads" layer.
        matches.Should().Contain(m =>
            m.GetProperty("kind").GetString() == "layer"
            && m.GetProperty("name").GetString()!.Contains("Parcels", StringComparison.OrdinalIgnoreCase));
        matches.Should().NotContain(m =>
            m.GetProperty("name").GetString()!.Contains("Roads", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_resolve_entity")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ResolveEntity_WhenLimited_ReportsTotalAndTruncated()
    {
        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("resolve-trunc", ResolveEntityTool.ToolName, """{"text":"parcels","limit":1}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("matchCount").GetInt32().Should().BeGreaterThan(1);
        structured.GetProperty("returnedCount").GetInt32().Should().Be(1);
        structured.GetProperty("truncated").GetBoolean().Should().BeTrue();
        structured.GetProperty("matches").GetArrayLength().Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_resolve_entity")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ResolveEntity_MissingText_ReturnsStructuredError()
    {
        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("resolve-2", ResolveEntityTool.ToolName, """{"text":"   "}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue("blank text is an invalid argument");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_resolve_entity")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ResolveEntity_OverlongText_ReturnsStructuredError()
    {
        var surface = BuildSurface();
        var overlong = new string('a', ResolveEntityTool.MaxQueryLength + 1);
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("resolve-long", ResolveEntityTool.ToolName, JsonSerializer.Serialize(new { text = overlong })),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_resolve_entity")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ResolveEntity_ManyDuplicateTokens_StillMatchesAndHonoursCancellation()
    {
        var surface = BuildSurface();
        var query = string.Join(' ', Enumerable.Repeat("xx", 60).Append("parcels"));
        query.Length.Should().BeLessThanOrEqualTo(ResolveEntityTool.MaxQueryLength);

        var matched = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("resolve-tokens", ResolveEntityTool.ToolName, JsonSerializer.Serialize(new { text = query })),
            CancellationToken.None);

        matched!.Error.Should().BeNull();
        matched.Result!.Value.GetProperty("isError").GetBoolean().Should().BeFalse();
        matched.Result!.Value.GetProperty("structuredContent").GetProperty("matchCount").GetInt32().Should().BeGreaterThan(0);

        using var cts = new CancellationTokenSource();
        var cancellingServices = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton<IMetadataV2GraphProvider>(new CancellingGraphProvider(BuildGraphProvider(), cts))
            .BuildServiceProvider();
        var tool = new ResolveEntityTool(_jobService, NullLogger<ResolveEntityTool>.Instance);

        var act = () => tool.InvokeAsync(
            AuthenticatedContext(cancellingServices),
            Json("""{"text":"parcels"}"""),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class CancellingGraphProvider(
        TestMetadataV2GraphProvider inner,
        CancellationTokenSource cts) : IMetadataV2GraphProvider
    {
        public async ValueTask<Honua.Core.Features.Metadata.Domain.V2.MetadataV2GraphSnapshot> GetCurrentAsync(
            CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.GetCurrentAsync(cancellationToken);
            await cts.CancelAsync();
            return snapshot;
        }

        public ValueTask<Honua.Core.Features.Metadata.Domain.V2.MetadataV2GraphSnapshot?> GetByRevisionAsync(
            long revision,
            CancellationToken cancellationToken = default)
            => inner.GetByRevisionAsync(revision, cancellationToken);
    }

    [UnitTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp tools/call honua_list_capabilities")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListCapabilities_ProjectsLiveToolAndResourceCatalog()
    {
        var surface = BuildSurface();
        var services = BuildServices(surface);

        var response = await surface.DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("caps-1", ListCapabilitiesTool.ToolName, "{}"),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();

        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("serverName").GetString().Should().Be("honua.operator.mcp");
        structured.GetProperty("protocolVersions").EnumerateArray()
            .Select(v => v.GetString())
            .Should().Contain("2025-06-18");

        var toolNames = structured.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToArray();
        toolNames.Should().Contain(ListCapabilitiesTool.ToolName);
        toolNames.Should().Contain(ResolveEntityTool.ToolName);
        structured.GetProperty("toolCount").GetInt32().Should().Be(toolNames.Length);

        // Every tool entry carries the LLM-grade metadata a cold client needs.
        foreach (var tool in structured.GetProperty("tools").EnumerateArray())
        {
            tool.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
            tool.TryGetProperty("readOnly", out _).Should().BeTrue();
            tool.GetProperty("workflowFamily").GetString().Should().NotBeNullOrWhiteSpace();
        }

        // The feature catalog grounding resource is surfaced for the client LLM.
        structured.GetProperty("groundingResources").EnumerateArray()
            .Select(u => u.GetString())
            .Should().Contain("honua://catalog/features");
    }

    [UnitTest]
    public async Task ListCapabilities_DefaultIsBoundedAndAdminFullExportIsExplicit()
    {
        var listTool = new ListCapabilitiesTool(_jobService, NullLogger<ListCapabilitiesTool>.Instance);
        var tools = Enumerable.Range(0, 14)
            .Select(i => (IMcpTool)new StubTool($"honua_long_tail_{i:D2}"))
            .Append(listTool)
            .ToArray();
        var surface = new McpDataAccessSurface(
            tools,
            [new FeatureCatalogResource(_jobService, NullLogger<FeatureCatalogResource>.Instance)],
            NullLogger<McpDataAccessSurface>.Instance);
        var services = BuildServices(surface);

        var bounded = await surface.DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("caps-bounded", ListCapabilitiesTool.ToolName, "{}"),
            CancellationToken.None);
        var boundedContent = bounded!.Result!.Value.GetProperty("structuredContent");
        boundedContent.GetProperty("tools").GetArrayLength().Should().Be(12);
        boundedContent.GetProperty("totalToolCount").GetInt32().Should().Be(15);
        boundedContent.GetProperty("nextToolCursor").GetString().Should().NotBeNullOrWhiteSpace();

        var denied = await surface.DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("caps-denied", ListCapabilitiesTool.ToolName, """{"fullExport":true}"""),
            CancellationToken.None);
        denied!.Error.Should().BeNull();
        denied.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();

        var adminContext = AuthenticatedContext(services);
        ((ClaimsIdentity)adminContext.User.Identity!).AddClaim(new Claim(ClaimTypes.Role, "admin"));
        var exported = await surface.DispatchAsync(
            adminContext,
            ToolCall("caps-full", ListCapabilitiesTool.ToolName, """{"fullExport":true}"""),
            CancellationToken.None);
        var exportedContent = exported!.Result!.Value.GetProperty("structuredContent");
        exportedContent.GetProperty("tools").GetArrayLength().Should().Be(15);
        exportedContent.TryGetProperty("nextToolCursor", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task ListCapabilities_WithRegistry_ReportsCatalogPublishedToolsButNotOrphanRuntimeTools()
    {
        // Capability truth for the published set. A tool projected
        // from the canonical operation catalog is bound through its operation
        // descriptor, so the manifest reports it; any other runtime tool without a
        // registry descriptor is still withheld.
        var listTool = new ListCapabilitiesTool(_jobService, NullLogger<ListCapabilitiesTool>.Instance);
        var published = new PublishedOperationTool(AdminReadDescriptor(), "cat-v1", NullLogger.Instance);
        var orphan = new StubTool("honua_not_in_registry");
        var surface = new McpDataAccessSurface(
            [listTool],
            [],
            NullLogger<McpDataAccessSurface>.Instance,
            toolSources: [new FixedToolSource(published, orphan)]);
        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider());
        services.AddSingleton(surface);
        services.AddSingleton<ICapabilityRegistry>(new CapabilityRegistry());
        await using var provider = services.BuildServiceProvider();
        var adminContext = AuthenticatedContext(provider);
        ((ClaimsIdentity)adminContext.User.Identity!).AddClaim(new Claim(ClaimTypes.Role, "admin"));

        var exported = await surface.DispatchAsync(
            adminContext,
            ToolCall("caps-published", ListCapabilitiesTool.ToolName, """{"fullExport":true}"""),
            CancellationToken.None);

        var content = exported!.Result!.Value.GetProperty("structuredContent");
        var names = content.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString())
            .ToArray();
        names.Should().BeEquivalentTo([ListCapabilitiesTool.ToolName, "honua_admin_test_read"]);
        content.GetProperty("totalToolCount").GetInt32().Should().Be(2);
    }

    [UnitTest]
    public void DiscoveryModels_AreResolvableFromSourceGeneratedContext()
    {
        // AOT guard: the discovery DTOs must be source-generated for the explicit
        // serialization the tools perform.
        DiscoveryJsonContext.Default.McpResolveEntityArgument.Should().NotBeNull();
        DiscoveryJsonContext.Default.McpResolveEntityOutput.Should().NotBeNull();
        DiscoveryJsonContext.Default.McpListCapabilitiesArgument.Should().NotBeNull();
        DiscoveryJsonContext.Default.McpListCapabilitiesOutput.Should().NotBeNull();
    }

    private McpDataAccessSurface BuildSurface() => new(
        [
            new ResolveEntityTool(_jobService, NullLogger<ResolveEntityTool>.Instance),
            new ListCapabilitiesTool(_jobService, NullLogger<ListCapabilitiesTool>.Instance)
        ],
        [
            new FeatureCatalogResource(_jobService, NullLogger<FeatureCatalogResource>.Instance)
        ],
        NullLogger<McpDataAccessSurface>.Instance);

    private static TestMetadataV2GraphProvider BuildGraphProvider() =>
        new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "Parcels")
            .AddStorageBinding("bind-parcels", "res-parcels", "public.parcels", storageLayerId: 1)
            .AddResource("res-roads", "Roads")
            .AddStorageBinding("bind-roads", "res-roads", "public.roads", storageLayerId: 2)
            .AddService("svc-parcels", "Parcels")
            .AddPublication("pub-parcels", "svc-parcels", "res-parcels", layerIndex: 0, storageBindingId: "bind-parcels")
            .AddService("svc-roads", "Roads")
            .AddPublication("pub-roads", "svc-roads", "res-roads", layerIndex: 0, storageBindingId: "bind-roads")
            .BuildProvider();

    private static ServiceProvider BuildServices(McpDataAccessSurface? surface = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider());
        if (surface is not null)
        {
            services.AddSingleton(surface);
        }

        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext AuthenticatedContext(IServiceProvider services)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services;
        return context;
    }

    private static McpJsonRpcRequest ToolCall(string id, string toolName, string argumentsJson) => new()
    {
        JsonRpc = "2.0",
        Id = JsonString(id),
        Method = "tools/call",
        Params = Json($$"""{"name":"{{toolName}}","arguments":{{argumentsJson}}}""")
    };

    private static JsonElement JsonString(string value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return document.RootElement.Clone();
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static OperationDescriptor AdminReadDescriptor() => new()
    {
        OperationId = "admin.test.read",
        ProviderId = "test",
        Title = "Read test settings",
        Description = "Read deterministic admin test settings.",
        Category = "admin",
        InputSchema = [],
        OutputSchema = [],
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.None,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.None,
            SideEffectClass = OperationSideEffectClass.ReadOnly,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = false,
        },
    };

    private sealed class FixedToolSource(params IMcpTool[] tools) : IMcpToolSource
    {
        public ValueTask<IReadOnlyList<IMcpTool>> GetToolsAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<IMcpTool>>(tools);
    }

    private sealed class StubTool(string name) : IMcpTool
    {
        public string Name => name;
        public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;
        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;
        public McpToolDescriptor Describe() => new()
        {
            Name = Name,
            Description = "Long-tail operation available through bounded discovery.",
            InputSchema = Json("""{"type":"object"}"""),
            Annotations = McpToolAnnotationSets.ReadOnly(Name),
        };

        public Task<McpToolsCallResult> InvokeAsync(
            HttpContext httpContext,
            JsonElement? arguments,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
