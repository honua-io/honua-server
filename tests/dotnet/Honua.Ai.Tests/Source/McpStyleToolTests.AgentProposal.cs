// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpStyleToolTests
{
    private const string CurrentCatalogStyleJson = """{"version":8,"sources":{},"layers":[{"id":"parcels","type":"fill","paint":{"fill-color":"#0000ff"}}]}""";
    private const string ProposedCatalogStyleJson = """{"version":8,"sources":{},"layers":[{"id":"parcels","type":"fill","paint":{"fill-color":"#ef2020"}}]}""";

    private static ClaimsPrincipal ScopedAdminWriteAgentPrincipal(params string[] readGrants)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.Name, "ai-agent-key"),
            new(ClaimTypes.Role, AdminApiKeyPermission.ScopedAdminRole),
            new("auth_type", "admin-api-key"),
            new("api_key_id", "11111111-1111-1111-1111-111111111111"),
            new("permission", AgentPrincipal.AgentGrant),
            new("permission", "admin:write"),
        ];
        claims.AddRange(readGrants.Select(grant => new Claim("permission", grant)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
    }

    private static ClaimsPrincipal NonAdminPublisherPrincipal(params string[] extraRoles)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, "user-publisher"),
            new(ClaimTypes.Name, "publisher"),
            new(ClaimTypes.Role, "publisher"),
        ];
        claims.AddRange(extraRoles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private static TestMetadataV2GraphProvider GraphWithReadWriteSplitPolicy()
    {
        var policy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["publisher"], AllowedWriteRoles = ["gis-admin"] };
        return new TestMetadataV2GraphBuilder()
            .AddResource(ResourceId, "Parcels Dataset", accessPolicy: policy)
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddService(ServiceId, ServiceName, accessPolicy: policy)
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: LayerIndex, storageBindingId: "bind-parcels")
            .BuildProvider();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_ScopedAdminWriteAgentKey_ProposesWithBeforeAfterDiffAndPinsStyles()
    {
        var currentStyle = Preset("style_current", 1) with { Title = "Current Blue", MapLibreStyleJson = CurrentCatalogStyleJson };
        var proposedStyle = Preset(PresetStyleId, 2) with { Title = "Proposed Red", MapLibreStyleJson = ProposedCatalogStyleJson };
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>()).Returns([currentStyle]);
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(proposedStyle);
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var capture = CreateCapturingApprovalBridge("agent-style-proposal", "agent-style-audit");

        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new() { Catalog = catalog, GraphSync = graphSync, ApprovalBridge = capture.Bridge, Caller = ScopedAdminWriteAgentPrincipal("read:*"), RequestPath = "/mcp" });

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("approvalRequired").GetBoolean().Should().BeTrue(response.Result.Value.ToString());
        structured.GetProperty("proposalId").GetString().Should().Be("agent-style-proposal");

        AssertCapturedDiffAndPins(capture);
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    private static void AssertCapturedDiffAndPins(CapturedStyleApproval capture)
    {
        capture.Gateway.Should().NotBeNull();
        capture.Gateway!.Plan!.Diff.Should().NotBeEmpty("approvers must see the before/after style change");
        var diffText = string.Join("\n", capture.Gateway.Plan.Diff);
        diffText.Should().Contain("style_current").And.Contain("Current Blue").And.Contain("#0000ff");
        diffText.Should().Contain(PresetStyleId).And.Contain("Proposed Red").And.Contain("#ef2020");
        capture.Replay.Should().NotBeNull();
        capture.Replay!.Parameters.Should().ContainKey("expectedBeforeStyleFingerprint");
        capture.Replay.Parameters.Should().ContainKey("expectedAfterStyleFingerprint");
    }

    private static CapturedStyleApproval CreateCapturingApprovalBridge(string proposalId, string auditId)
    {
        var capture = new CapturedStyleApproval();
        capture.Bridge.CreateProposalAsync(
                Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var mapper = new StylePresetApprovalMapper();
                capture.Gateway = mapper.Map(new OperationApprovalRequestContext
                {
                    Descriptor = call.Arg<IOperationDescriptor>(),
                    Request = call.Arg<OperationRequest>(),
                    Context = call.Arg<OperationPolicyContext>(),
                    Decision = call.Arg<PolicyDecision>(),
                });
                capture.Replay = mapper.MapReplay(capture.Gateway).Request;
                return new OperationApprovalBridgeResult { IsDurable = true, ProposalId = proposalId, AuditId = auditId };
            });
        return capture;
    }

    private sealed class CapturedStyleApproval
    {
        public IOperationApprovalBridge Bridge { get; } = Substitute.For<IOperationApprovalBridge>();
        public OperationGatewayRequest? Gateway { get; set; }
        public OperationRequest? Replay { get; set; }
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_ScopedAdminWriteAgentKey_DryRunIsReadOnlyAndPermittedForReadableLayer()
    {
        var proposedStyle = Preset(PresetStyleId, 1) with { MapLibreStyleJson = ProposedCatalogStyleJson };
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(proposedStyle);
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var bridge = Substitute.For<IOperationApprovalBridge>();

        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}", "dryRun": true }""",
            new() { Catalog = catalog, GraphSync = graphSync, ApprovalBridge = bridge, Caller = ScopedAdminWriteAgentPrincipal($"read:{ServiceName}/*"), RequestPath = "/mcp" });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        structured.GetProperty("applied").GetBoolean().Should().BeFalse();

        await bridge.DidNotReceiveWithAnyArgs().CreateProposalAsync(default!, default!, default!, default!, default);
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_ScopedAdminWriteAgentKey_UnreadableLayer_IsRefused()
    {
        var proposedStyle = Preset(PresetStyleId, 1);
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(proposedStyle);
        var bridge = Substitute.For<IOperationApprovalBridge>();

        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new() { Catalog = catalog, ApprovalBridge = bridge, Caller = ScopedAdminWriteAgentPrincipal("read:OtherService/*"), RequestPath = "/mcp" });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be("permission_denied");
        await bridge.DidNotReceiveWithAnyArgs().CreateProposalAsync(default!, default!, default!, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_NonAgentDirectApply_StillRequiresLayerAdminAccess()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset(PresetStyleId, 1));
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var argsJson = $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""";

        var directResponse = await DispatchAsync(ApplyStylePresetTool.ToolName, argsJson, new()
        {
            Catalog = catalog,
            GraphSync = graphSync,
            GraphProvider = GraphWithReadWriteSplitPolicy(),
            Caller = NonAdminPublisherPrincipal(),
        });

        directResponse!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        directResponse.Result.Value.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be("permission_denied");
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);

        var bridge = CreateStubApprovalBridge("pub-agent-prop", "pub-agent-audit");
        var proposalResponse = await DispatchAsync(ApplyStylePresetTool.ToolName, argsJson, new()
        {
            Catalog = catalog,
            GraphSync = graphSync,
            GraphProvider = GraphWithReadWriteSplitPolicy(),
            ApprovalBridge = bridge,
            Caller = NonAdminPublisherPrincipal("agent"),
        });

        proposalResponse!.Result!.Value.GetProperty("structuredContent").GetProperty("proposalId").GetString().Should().Be("pub-agent-prop");
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
    }

    private static IOperationApprovalBridge CreateStubApprovalBridge(string proposalId, string auditId)
    {
        var bridge = Substitute.For<IOperationApprovalBridge>();
        bridge.CreateProposalAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>())
            .Returns(new OperationApprovalBridgeResult { IsDurable = true, ProposalId = proposalId, AuditId = auditId });
        return bridge;
    }

    [Theory]
    [InlineData("before-catalog-changed")]
    [InlineData("before-layer-style-changed")]
    [InlineData("after-catalog-changed")]
    [InlineData("after-layer-style-changed")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ApprovedPresetReplay_RejectsWhenBeforeOrAfterStyleChanged(string drift)
    {
        await using var harness = new StyleDriftHarness(drift);
        var replay = await harness.PrepareMappedReplayAsync();
        harness.ApplyDrift(drift);

        var approvalContext = new OperationPolicyContext { ApprovedProposalId = "prop-drifted" };
        Func<Task> act = async () =>
        {
            var checkedRequest = await harness.Executor.PrepareAsync(replay, approvalContext);
            _ = await harness.Executor.SubmitAsync(checkedRequest, approvalContext);
        };

        await act.Should().ThrowAsync<ArgumentException>();
        await harness.AssertNoWritesAsync();
    }

    private sealed class StyleDriftHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly string _styleId;
        private StyleCatalogRecord[] _currentCatalogStyles;
        private StyleCatalogRecord? _targetCatalogStyle;
        private OgcLayerStyleRevision _currentLayerRevision = new(CurrentLayerStyleVersion, PreviousLayerStyleJson);
        private OgcStylesheet _sourceLayerStylesheet = new(OgcListedStyleJson, "application/vnd.mapbox.style+json", OgcStyleEncoding.GlStyle);

        public IStyleCatalog Catalog { get; } = Substitute.For<IStyleCatalog>();
        public IOgcStyleProjection Projection { get; } = Substitute.For<IOgcStyleProjection>();
        public IMetadataV2StyleGraphSync GraphSync { get; } = Substitute.For<IMetadataV2StyleGraphSync>();
        public StylePresetExecutor Executor { get; }

        public StyleDriftHarness(string drift)
        {
            var isLayerCopy = drift.EndsWith("layer-style-changed", StringComparison.Ordinal);
            _styleId = isLayerCopy ? OgcListedStyleId : PresetStyleId;
            _currentCatalogStyles = isLayerCopy ? [] : [Preset("style_before", 1) with { MapLibreStyleJson = CurrentCatalogStyleJson }];
            _targetCatalogStyle = isLayerCopy ? null : Preset(PresetStyleId, 1) with { MapLibreStyleJson = ProposedCatalogStyleJson };
            ConfigureSubstitutes();
            _services = new ServiceCollection()
                .AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider())
                .AddSingleton(Catalog).AddSingleton(Projection).AddSingleton(GraphSync).AddSingleton(TimeProvider.System)
                .BuildServiceProvider();
            Executor = new StylePresetExecutor(_services);
        }

        private void ConfigureSubstitutes()
        {
            Catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>()).Returns(_ => _currentCatalogStyles);
            Catalog.GetStyleAsync(_styleId, Arg.Any<CancellationToken>()).Returns(_ => _targetCatalogStyle);
            Catalog.AssociatePrimaryLayerAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => _targetCatalogStyle);
            Projection.GetLayerStyleRevisionAsync(StorageLayerId, Arg.Any<CancellationToken>()).Returns(_ => _currentLayerRevision);
            Projection.GetStyleMetadataAsync(OgcListedStyleId, Arg.Any<CancellationToken>())
                .Returns(new OgcStyleMetadata(OgcListedStyleId, "Field points", null, [], null, "4"));
            Projection.GetPublishedStylesheetAsync(OgcListedStyleId, OgcStyleEncoding.GlStyle, Arg.Any<CancellationToken>()).Returns(_ => _sourceLayerStylesheet);
            Projection.UpdateLayerStyleAsync(Arg.Any<OgcLayerStyleWrite>(), Arg.Any<CancellationToken>())
                .Returns(new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null) { StorageLayerId = StorageLayerId });
        }

        public async Task<OperationRequest> PrepareMappedReplayAsync()
        {
            var prepared = await Executor.PrepareAsync(new OperationRequest
            {
                OperationId = StylePresetOperation.OperationId,
                Parameters = new Dictionary<string, string?>
                {
                    ["serviceId"] = ServiceId,
                    ["serviceLayerIndex"] = LayerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["styleId"] = _styleId,
                },
            }, new OperationPolicyContext());
            var mapper = new StylePresetApprovalMapper();
            var gateway = mapper.Map(new OperationApprovalRequestContext
            {
                Descriptor = StylePresetOperation.BuildDescriptor(),
                Request = prepared,
                Context = new OperationPolicyContext { PrincipalId = "ApiKey:api-key:11111111-1111-1111-1111-111111111111" },
                Decision = new PolicyDecision { Kind = PolicyDecisionKind.RequireApproval, Reason = "agent approval" },
            });
            return mapper.MapReplay(gateway).Request;
        }

        public void ApplyDrift(string drift)
        {
            if (drift == "before-catalog-changed")
            {
                _currentCatalogStyles = [Preset("style_other", 2) with { MapLibreStyleJson = CurrentCatalogStyleJson }];
            }
            else if (drift == "before-layer-style-changed")
            {
                _currentLayerRevision = new OgcLayerStyleRevision(CurrentLayerStyleVersion + 1, PreviousLayerStyleJson);
            }
            else if (drift == "after-catalog-changed")
            {
                _targetCatalogStyle = Preset(PresetStyleId, 2) with { MapLibreStyleJson = """{"version":8,"sources":{},"layers":[{"id":"parcels","type":"fill","paint":{"fill-color":"#00ff00"}}]}""" };
            }
            else if (drift == "after-layer-style-changed")
            {
                _sourceLayerStylesheet = new OgcStylesheet("""{"version":8,"sources":{},"layers":[{"id":"pts","type":"circle","paint":{"circle-color":"#00ff00"}}]}""", "application/vnd.mapbox.style+json", OgcStyleEncoding.GlStyle);
            }
        }

        public async Task AssertNoWritesAsync()
        {
            await Catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
            await Projection.DidNotReceiveWithAnyArgs().UpdateLayerStyleAsync(default!, default);
            await GraphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task PrepareAsync_CallerSuppliedBeforeAfterSummary_IsOverwrittenFromLiveState()
    {
        var currentStyle = Preset("style_real_before", 1) with { Title = "Real Before", MapLibreStyleJson = CurrentCatalogStyleJson };
        var proposedStyle = Preset(PresetStyleId, 2) with { Title = "Real After", MapLibreStyleJson = ProposedCatalogStyleJson };
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>()).Returns([currentStyle]);
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(proposedStyle);

        await using var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider())
            .AddSingleton(catalog)
            .AddSingleton(Substitute.For<IMetadataV2StyleGraphSync>())
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        var executor = new StylePresetExecutor(services);

        var prepared = await executor.PrepareAsync(new OperationRequest
        {
            OperationId = StylePresetOperation.OperationId,
            Parameters = new Dictionary<string, string?>
            {
                ["serviceId"] = ServiceId,
                ["serviceLayerIndex"] = LayerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["styleId"] = PresetStyleId,
                [StylePresetTargetPin.BeforeStyleSummaryKey] = "spoofed harmless before",
                [StylePresetTargetPin.AfterStyleSummaryKey] = "spoofed harmless after",
                [StylePresetTargetPin.ApplyModeSummaryKey] = "spoofed mode",
            },
        }, new OperationPolicyContext());

        prepared.Parameters[StylePresetTargetPin.BeforeStyleSummaryKey].Should().Contain("style_real_before").And.NotContain("spoofed");
        prepared.Parameters[StylePresetTargetPin.AfterStyleSummaryKey].Should().Contain(PresetStyleId).And.NotContain("spoofed");
        prepared.Parameters[StylePresetTargetPin.ApplyModeSummaryKey].Should().Be("bind catalog style as primary");
    }
}
