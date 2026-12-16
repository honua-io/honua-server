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

        OperationGatewayRequest? capturedGateway = null;
        OperationRequest? capturedReplay = null;
        var bridge = Substitute.For<IOperationApprovalBridge>();
        bridge.CreateProposalAsync(
                Arg.Any<IOperationDescriptor>(),
                Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(),
                Arg.Any<PolicyDecision>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var mapper = new StylePresetApprovalMapper();
                capturedGateway = mapper.Map(new OperationApprovalRequestContext
                {
                    Descriptor = call.Arg<IOperationDescriptor>(),
                    Request = call.Arg<OperationRequest>(),
                    Context = call.Arg<OperationPolicyContext>(),
                    Decision = call.Arg<PolicyDecision>(),
                });
                capturedReplay = mapper.MapReplay(capturedGateway).Request;
                return new OperationApprovalBridgeResult
                {
                    IsDurable = true,
                    ProposalId = "agent-style-proposal",
                    AuditId = "agent-style-audit",
                };
            });

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                ApprovalBridge = bridge,
                Caller = ScopedAdminWriteAgentPrincipal("read:*"),
                RequestPath = "/mcp",
            });

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("approvalRequired").GetBoolean().Should().BeTrue(response.Result.Value.ToString());
        structured.GetProperty("proposalId").GetString().Should().Be("agent-style-proposal");

        capturedGateway.Should().NotBeNull();
        capturedGateway!.Plan!.Diff.Should().NotBeEmpty("approvers must see the before/after style change");
        var diffText = string.Join("\n", capturedGateway.Plan.Diff);
        diffText.Should().Contain("style_current").And.Contain("Current Blue").And.Contain("#0000ff");
        diffText.Should().Contain(PresetStyleId).And.Contain("Proposed Red").And.Contain("#ef2020");

        capturedReplay.Should().NotBeNull();
        capturedReplay!.Parameters.Should().ContainKey("expectedBeforeStyleFingerprint");
        capturedReplay.Parameters.Should().ContainKey("expectedAfterStyleFingerprint");

        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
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

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}", "dryRun": true }""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                ApprovalBridge = bridge,
                Caller = ScopedAdminWriteAgentPrincipal($"read:{ServiceName}/*"),
                RequestPath = "/mcp",
            });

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

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new()
            {
                Catalog = catalog,
                ApprovalBridge = bridge,
                Caller = ScopedAdminWriteAgentPrincipal("read:OtherService/*"),
                RequestPath = "/mcp",
            });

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
        var proposedStyle = Preset(PresetStyleId, 1);
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(proposedStyle);
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();

        var directResponse = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                GraphProvider = GraphWithReadWriteSplitPolicy(),
                Caller = NonAdminPublisherPrincipal(),
            });

        directResponse!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        directResponse.Result.Value.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be("permission_denied");
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);

        // The same publisher proposing as an agent (going through human approval) is allowed to file a proposal.
        var bridge = Substitute.For<IOperationApprovalBridge>();
        bridge.CreateProposalAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>())
            .Returns(new OperationApprovalBridgeResult { IsDurable = true, ProposalId = "pub-agent-prop", AuditId = "pub-agent-audit" });

        var proposalResponse = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new()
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
        var isLayerCopy = drift.EndsWith("layer-style-changed", StringComparison.Ordinal);
        var styleId = isLayerCopy ? OgcListedStyleId : PresetStyleId;
        var currentCatalogStyles = isLayerCopy
            ? Array.Empty<StyleCatalogRecord>()
            : [Preset("style_before", 1) with { MapLibreStyleJson = CurrentCatalogStyleJson }];
        var targetCatalogStyle = isLayerCopy
            ? null
            : Preset(PresetStyleId, 1) with { MapLibreStyleJson = ProposedCatalogStyleJson };
        var currentLayerRevision = new OgcLayerStyleRevision(CurrentLayerStyleVersion, PreviousLayerStyleJson);
        var sourceLayerStylesheet = new OgcStylesheet(OgcListedStyleJson, "application/vnd.mapbox.style+json", OgcStyleEncoding.GlStyle);

        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(_ => currentCatalogStyles);
        catalog.GetStyleAsync(styleId, Arg.Any<CancellationToken>())
            .Returns(_ => targetCatalogStyle);
        catalog.AssociatePrimaryLayerAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => targetCatalogStyle);

        var projection = Substitute.For<IOgcStyleProjection>();
        projection.GetLayerStyleRevisionAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(_ => currentLayerRevision);
        projection.GetStyleMetadataAsync(OgcListedStyleId, Arg.Any<CancellationToken>())
            .Returns(new OgcStyleMetadata(OgcListedStyleId, "Field points", null, [], null, "4"));
        projection.GetPublishedStylesheetAsync(OgcListedStyleId, OgcStyleEncoding.GlStyle, Arg.Any<CancellationToken>())
            .Returns(_ => sourceLayerStylesheet);
        projection.UpdateLayerStyleAsync(Arg.Any<OgcLayerStyleWrite>(), Arg.Any<CancellationToken>())
            .Returns(new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null) { StorageLayerId = StorageLayerId });

        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider())
            .AddSingleton(catalog)
            .AddSingleton(projection)
            .AddSingleton(graphSync)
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
                ["styleId"] = styleId,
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
        var replay = mapper.MapReplay(gateway).Request;

        // Mutate the live state after proposal creation, before approval replay.
        switch (drift)
        {
            case "before-catalog-changed":
                currentCatalogStyles = [Preset("style_other", 2) with { MapLibreStyleJson = CurrentCatalogStyleJson }];
                break;
            case "before-layer-style-changed":
                currentLayerRevision = new OgcLayerStyleRevision(CurrentLayerStyleVersion + 1, PreviousLayerStyleJson);
                break;
            case "after-catalog-changed":
                targetCatalogStyle = Preset(PresetStyleId, 2) with { MapLibreStyleJson = """{"version":8,"sources":{},"layers":[{"id":"parcels","type":"fill","paint":{"fill-color":"#00ff00"}}]}""" };
                break;
            case "after-layer-style-changed":
                sourceLayerStylesheet = new OgcStylesheet("""{"version":8,"sources":{},"layers":[{"id":"pts","type":"circle","paint":{"circle-color":"#00ff00"}}]}""", "application/vnd.mapbox.style+json", OgcStyleEncoding.GlStyle);
                break;
        }

        var approvalContext = new OperationPolicyContext { ApprovedProposalId = "prop-drifted" };
        Func<Task> act = async () =>
        {
            var checkedRequest = await executor.PrepareAsync(replay, approvalContext);
            _ = await executor.SubmitAsync(checkedRequest, approvalContext);
        };

        await act.Should().ThrowAsync<ArgumentException>();
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await projection.DidNotReceiveWithAnyArgs().UpdateLayerStyleAsync(default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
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
