// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Styling;
using Microsoft.Extensions.Options;
using Honua.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authorization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Services;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed partial class McpStyleToolTests
{
    private const string ServiceId = "svc-parcels";
    private const string ServiceName = "Parcels";
    private const string ResourceId = "res-parcels";
    private const int LayerIndex = 0;
    private const int StorageLayerId = 42;
    private const string PresetStyleId = "style_flood_depth";

    private readonly IGeoprocessingJobService _jobService = Substitute.For<IGeoprocessingJobService>();

    private static StyleCatalogRecord Preset(string styleId = PresetStyleId, int version = 3) => new()
    {
        StyleId = styleId,
        Title = "Flood depth",
        Description = "Graduated flood depth ramp.",
        MapLibreStyleJson = "{\"version\":8,\"layers\":[]}",
        StyleVersion = version
    };

    // ---------------------------------------------------------------
    // honua_get_style
    // ---------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_ByStyleId_ReturnsStyleRefWithInlinedStylesheet()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());

        var response = await DispatchAsync(
            GetStyleTool.ToolName,
            $$"""{ "styleId": "{{PresetStyleId}}", "encoding": "mapbox-style", "includeStylesheet": true }""",
            new() { Catalog = catalog });

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("styleId").GetString().Should().Be(PresetStyleId);
        structured.GetProperty("styleVersion").GetInt32().Should().Be(3);

        var encodings = structured.GetProperty("encodings").EnumerateArray().ToArray();
        encodings.Should().Contain(e => e.GetProperty("encoding").GetString() == "mapbox-style");
        var glStyle = encodings.Single(e => e.GetProperty("encoding").GetString() == "mapbox-style");
        // includeStylesheet inlines the canonical MapLibre body for the selected encoding.
        glStyle.GetProperty("inlineBody").GetString().Should().Contain("\"version\":8");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_LabelsStoredWithoutGlyphs_InlinesTheGlyphRoute()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset() with
        {
            MapLibreStyleJson = """{"version":8,"layers":[{"id":"labels","type":"symbol","layout":{"text-field":["get","name"]}}]}"""
        });

        var response = await DispatchAsync(
            GetStyleTool.ToolName,
            $$"""{ "styleId": "{{PresetStyleId}}", "includeStylesheet": true }""",
            new() { Catalog = catalog });

        var glStyle = response!.Result!.Value.GetProperty("structuredContent").GetProperty("encodings").EnumerateArray()
            .Single(encoding => encoding.GetProperty("encoding").GetString() == "mapbox-style");
        using var stylesheet = JsonDocument.Parse(glStyle.GetProperty("inlineBody").GetString()!);
        stylesheet.RootElement.GetProperty("glyphs").GetString().Should().Be("/api/styles/glyphs/{fontstack}/{range}.pbf");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_ByLayer_ResolvesLayerPrimaryStyle()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Preset() });
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());

        var response = await DispatchAsync(
            GetStyleTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}} }""",
            new() { Catalog = catalog });

        response!.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("styleId").GetString()
            .Should().Be(PresetStyleId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_style")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GetStyle_NoArguments_ListsAvailableStyles()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.ListStylesAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Preset(), Preset("style_parcels", 1) });

        var response = await DispatchAsync(GetStyleTool.ToolName, "{}", new() { Catalog = catalog });

        response!.Error.Should().BeNull();
        var styles = response.Result!.Value.GetProperty("structuredContent")
            .GetProperty("styles").EnumerateArray().ToArray();
        // The catalog styles plus the layer's own default, exactly as OGC API - Styles lists them.
        styles.Select(s => s.GetProperty("styleId").GetString())
            .Should().BeEquivalentTo(PresetStyleId, "style_parcels", ResourceId);
        styles.Single(s => s.GetProperty("styleId").GetString() == PresetStyleId)
            .GetProperty("uri").GetString().Should().Be($"honua://styles/{PresetStyleId}");
    }

    // ---------------------------------------------------------------
    // honua_apply_style_preset
    // ---------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_BindsPresetAndSyncsGraph()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        catalog.AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset() with { Title = "Revised preset", StyleVersion = 2 });
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new() { Catalog = catalog, GraphSync = graphSync });

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("styleId").GetString().Should().Be(PresetStyleId);
        structured.GetProperty("applied").GetBoolean().Should().BeTrue();
        structured.GetProperty("title").GetString().Should().Be("Revised preset");
        structured.GetProperty("styleVersion").GetInt32().Should().Be(2);
        structured.GetProperty("serviceLayerIndex").GetInt32().Should().Be(LayerIndex);

        // The preset was bound as the layer's primary style and the graph reconciled.
        await catalog.Received(1).AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>());
        await graphSync.Received(1).SyncLayerStylesAsync(StorageLayerId, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_UnknownPreset_ReturnsInvalidArgumentNamingValidPresets()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync("style_missing", Arg.Any<CancellationToken>()).Returns((StyleCatalogRecord?)null);
        catalog.ListStylesAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Preset(), Preset("style_parcels", 1) });
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "style_missing" }""",
            new() { Catalog = catalog, GraphSync = graphSync });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("message").GetString().Should()
            .Contain("style_missing").And.Contain(PresetStyleId).And.Contain("style_parcels");

        // No binding or graph mutation happened for an unknown preset.
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_SnakeCaseDryRun_IsRefusedWithoutMutating()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        catalog.AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}", "dry_run": true }""",
            new() { Catalog = catalog, GraphSync = graphSync });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.ToString());
        result.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be("invalid_argument");
        result.ToString().Should().Contain("dry_run");
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_QueryOnlyPrincipal_ReturnsPermissionDenied()
    {
        // A query-only principal holds Read/Discover grants but not the
        // PublishedService.Publish authoring grant apply_style_preset requires.
        _jobService
            .EnsureCallerAuthorizedAsync(
                Arg.Any<ClaimsPrincipal>(),
                OperatorResourceType.PublishedService,
                OperatorOperation.Publish,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new GeoprocessingAuthorizationException(requiresAuthentication: false)));

        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new() { Catalog = catalog, GraphSync = graphSync });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be("permission_denied");

        // Authorization is enforced before any style binding is written.
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(false, false, "permission_denied")]
    [InlineData(true, true, "failed_precondition")]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_GovernanceDenies_LeavesCatalogAndGraphUntouched(
        bool adminAuthorized, bool approvalRequired, string errorCode)
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                AdminAuthorized = adminAuthorized,
                ApprovalRequired = approvalRequired,
            });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be(errorCode);
        if (approvalRequired)
        {
            result.GetProperty("structuredContent").TryGetProperty("proposalId", out _).Should().BeFalse();
        }
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(PolicyDecisionKind.Deny)]
    [InlineData(PolicyDecisionKind.RequireApproval)]
    [InlineData(PolicyDecisionKind.DryRunFirst)]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_OperationPolicyBlocks_LeavesCatalogAndGraphUntouched(
        PolicyDecisionKind policyDecision)
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new() { Catalog = catalog, GraphSync = graphSync, PolicyDecision = policyDecision });

        response!.Error.Should().BeNull();
        response.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_ApprovalProposal_PreservesTargetWithoutActuation(bool dryRun)
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var bridge = Substitute.For<IOperationApprovalBridge>();
        bridge.CreateProposalAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var mapper = new StylePresetApprovalMapper();
                var gateway = mapper.Map(new OperationApprovalRequestContext
                {
                    Descriptor = call.Arg<IOperationDescriptor>(),
                    Request = call.Arg<OperationRequest>(),
                    Context = call.Arg<OperationPolicyContext>(),
                    Decision = call.Arg<PolicyDecision>(),
                });
                gateway.Plan!.Summary.Should().Contain(ServiceId).And.Contain("layer '0'").And.Contain(PresetStyleId);
                gateway.Plan.Summary.Should().StartWith(dryRun ? "Preview" : "Apply");
                var replay = mapper.MapReplay(gateway);
                replay.Request.DryRun.Should().Be(dryRun);
                replay.Request.OperationId.Should().Be(StylePresetOperation.OperationId);
                replay.Request.Parameters["serviceId"].Should().Be(ServiceId);
                replay.Request.Parameters["serviceLayerIndex"].Should().Be("0");
                replay.Request.Parameters["styleId"].Should().Be(PresetStyleId);
                replay.Request.Parameters["expectedPublicationId"].Should().Be("pub-parcels");
                replay.Request.Parameters["expectedResourceId"].Should().Be(ResourceId);
                replay.Request.Parameters["expectedStorageBindingId"].Should().Be("bind-parcels");
                replay.Request.Parameters["expectedStorageLayerId"].Should().Be("42");
                call.Arg<OperationPolicyContext>().AuthorizationOutcome.Should().Be("authorized");
                return new OperationApprovalBridgeResult
                {
                    IsDurable = true,
                    ProposalId = "style-proposal",
                    AuditId = "style-audit",
                };
            });

        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}", "dryRun": {{(dryRun ? "true" : "false")}} }""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                PolicyDecision = PolicyDecisionKind.RequireApproval,
                ApprovalBridge = bridge,
            });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        structured.GetProperty("proposalId").GetString().Should().Be("style-proposal");
        await bridge.Received(1).CreateProposalAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
            Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_DryRunFirstPolicy_AllowsPreviewWithoutActuation()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}","dryRun":true}""",
            new() { Catalog = catalog, GraphSync = graphSync, PolicyDecision = PolicyDecisionKind.DryRunFirst });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var output = result.GetProperty("structuredContent");
        output.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        output.GetProperty("applied").GetBoolean().Should().BeFalse();
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_MissingRuntime_ReturnsStructuredUnavailable(
        bool includeApprovalRuntime, bool includeOperationRuntime, bool includeGraphSyncRuntime)
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}"}""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                IncludeApprovalRuntime = includeApprovalRuntime,
                IncludeOperationRuntime = includeOperationRuntime,
                IncludeGraphSyncRuntime = includeGraphSyncRuntime,
            });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be("unavailable");
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_PostCommitSyncFailure_ReportsAppliedWithWarning(bool cancelled)
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        catalog.AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        graphSync.SyncLayerStylesAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(cancelled ? new OperationCanceledException() : new InvalidOperationException("projection failed")));

        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}"}""",
            new() { Catalog = catalog, GraphSync = graphSync });
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var output = result.GetProperty("structuredContent");
        output.GetProperty("applied").GetBoolean().Should().BeTrue();
        output.GetProperty("warning").GetString().Should().Contain("reconciliation is pending");
        await graphSync.Received(1).SyncLayerStylesAsync(StorageLayerId, CancellationToken.None);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_AssociationNotApplied_DoesNotReportSuccessOrSync()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}"}""",
            new() { Catalog = catalog, GraphSync = graphSync });
        response!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_EditionPolicy_RequiresApprovalBeforeActuation()
    {
        var license = Substitute.For<ILicenseEntitlementService>();
        license.GetSnapshot().Returns(new LicenseSnapshot(HonuaEdition.Pro, true,
            LicenseValidationState.Valid, null, null, null, null, [], new HashSet<string>(), 1, null));
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var bridge = Substitute.For<IOperationApprovalBridge>();
        bridge.CreateProposalAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>())
            .Returns(new OperationApprovalBridgeResult
            {
                IsDurable = true,
                ProposalId = "tier-style-proposal",
                AuditId = "tier-style-audit",
            });
        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}"}""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                License = license,
                ApprovalBridge = bridge,
                PolicyOptions = new OperationPolicyOptions
                {
                    Enabled = true,
                    DefaultDecision = PolicyDecisionKind.Allow,
                    Rules = [new OperationPolicyRule { OperationId = StylePresetOperation.OperationId,
                        Tier = "pro", Decision = PolicyDecisionKind.RequireApproval }],
                },
            });
        response!.Result!.Value.GetProperty("structuredContent").GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        await bridge.Received(1).CreateProposalAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
            Arg.Is<OperationPolicyContext>(context => context.Tier == "pro"),
            Arg.Is<PolicyDecision>(decision => decision.Kind == PolicyDecisionKind.RequireApproval), Arg.Any<CancellationToken>());
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_DurableStoreUnavailable_PreservesDependencyReceipt()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}"}""",
            new() { Catalog = catalog, GraphSync = graphSync, InstanceStore = new UnavailableOperationInstanceStore() });
        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var output = result.GetProperty("structuredContent");
        output.GetProperty("code").GetString().Should().Be("unavailable");
        output.GetProperty("missingDependency").GetString().Should().Be("system-database");
        output.GetProperty("retryable").GetBoolean().Should().BeFalse();
        await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
        await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_RedisOffDirectExecution_AppliesWithNonDurableHandle()
    {
        // Owner decisions 3 and 20: a Redis-off host composes the dispatcher over the
        // non-durable direct store, so a policy-allowed preset applies and the tool answers
        // with the canonical handle marked durable=false (honua-release run 38249563601).
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        catalog.AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        var instanceStore = OperationsServiceCollectionExtensions.ComposeDispatcherInstanceStore(
            new UnavailableOperationInstanceStore());

        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}"}""",
            new() { Catalog = catalog, GraphSync = graphSync, InstanceStore = instanceStore });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        var output = result.GetProperty("structuredContent");
        output.GetProperty("status").GetString().Should().Be(nameof(OperationHandleStatus.Completed));
        output.GetProperty("operationId").GetString().Should().Be(StylePresetOperation.OperationId);
        output.GetProperty("operationInstanceId").GetString().Should().StartWith("opinst-");
        output.GetProperty("correlationId").GetString().Should().NotBeNullOrWhiteSpace();
        output.GetProperty("auditId").GetString().Should().NotBeNullOrWhiteSpace();
        output.GetProperty("applied").GetBoolean().Should().BeTrue();
        output.GetProperty("styleId").GetString().Should().Be(PresetStyleId);
        output.GetProperty("durable").GetBoolean().Should().BeFalse();
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.ApplyStylePresetOutputSchema);
        await catalog.Received(1).AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>());
        await graphSync.Received(1).SyncLayerStylesAsync(StorageLayerId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("publication")]
    [InlineData("storage")]
    [InlineData("missing-pin")]
    [InlineData("fallback-null")]
    [InlineData("fallback-invalid")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ApprovedPresetReplay_RequiresTheOriginalTarget(string mutation)
    {
        var fallback = mutation.StartsWith("fallback-", StringComparison.Ordinal);
        var publicationBindingId = mutation == "fallback-invalid" ? "missing-binding" : null;
        var graph = BuildGraphProvider(useFallbackBinding: fallback, publicationBindingId: publicationBindingId);
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        catalog.AssociatePrimaryLayerAsync(Arg.Any<int>(), PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        var graphSync = Substitute.For<IMetadataV2StyleGraphSync>();
        OperationRequest? capturedReplay = null;
        var bridge = Substitute.For<IOperationApprovalBridge>();
        bridge.CreateProposalAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var mapper = new StylePresetApprovalMapper();
                var gateway = mapper.Map(new OperationApprovalRequestContext
                {
                    Descriptor = call.Arg<IOperationDescriptor>(),
                    Request = call.Arg<OperationRequest>(),
                    Context = call.Arg<OperationPolicyContext>(),
                    Decision = call.Arg<PolicyDecision>(),
                });
                capturedReplay = mapper.MapReplay(gateway).Request;
                return new OperationApprovalBridgeResult
                {
                    IsDurable = true,
                    ProposalId = "pinned-style-proposal",
                    AuditId = "pinned-style-audit",
                };
            });
        var response = await DispatchAsync(ApplyStylePresetTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"styleId":"{{PresetStyleId}}"}""",
            new()
            {
                Catalog = catalog,
                GraphSync = graphSync,
                GraphProvider = graph,
                PolicyDecision = PolicyDecisionKind.RequireApproval,
                ApprovalBridge = bridge,
            });
        response!.Result!.Value.GetProperty("structuredContent").GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        var replay = capturedReplay ?? throw new InvalidOperationException("The proposal did not capture a replay request.");
        if (mutation is "publication" or "storage")
        {
            var rebound = BuildGraphProvider(storageLayerId: 77,
                resourceId: mutation == "publication" ? "res-rebound" : ResourceId,
                publicationId: mutation == "publication" ? "pub-rebound" : "pub-parcels",
                storageBindingId: "bind-rebound");
            graph.SetGraph((await rebound.GetCurrentAsync(CancellationToken.None)).Graph);
        }
        else if (fallback)
        {
            var rebound = BuildGraphProvider(storageBindingId: "bind-rebound",
                useFallbackBinding: true, publicationBindingId: publicationBindingId);
            graph.SetGraph((await rebound.GetCurrentAsync(CancellationToken.None)).Graph);
        }
        else if (mutation == "missing-pin")
        {
            replay = replay with
            {
                Parameters = replay.Parameters.Where(pair => !pair.Key.StartsWith("expected", StringComparison.Ordinal))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            };
        }

        using var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graph)
            .AddSingleton(catalog)
            .AddSingleton(graphSync)
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        var executor = new StylePresetExecutor(services);
        var context = new OperationPolicyContext { ApprovedProposalId = "pinned-style-proposal" };
        async Task<OperationHandle> ReplayAsync()
        {
            var prepared = await executor.PrepareAsync(replay, context);
            return await executor.SubmitAsync(prepared, context);
        }

        if (mutation == "unchanged")
        {
            (await ReplayAsync()).Status.Should().Be(OperationHandleStatus.Completed);
            await catalog.Received(1).AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>());
            await graphSync.Received(1).SyncLayerStylesAsync(StorageLayerId, CancellationToken.None);
        }
        else
        {
            Func<Task> act = async () => { _ = await ReplayAsync(); };
            await act.Should().ThrowAsync<ArgumentException>();
            await catalog.DidNotReceiveWithAnyArgs().AssociatePrimaryLayerAsync(default, default!, default);
            await graphSync.DidNotReceiveWithAnyArgs().SyncLayerStylesAsync(default, default);
        }
    }

    [Theory]
    [InlineData("applied")]
    [InlineData("reconciliation-pending")]
    [InlineData("failed")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/operations/style.apply-preset/submit")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task StylePresetExecution_RecordsTargetAndOutcome(string outcome)
    {
        using var parent = new Activity("style-telemetry-test").Start();
        var recorded = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Honua",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "style.apply-preset.execute" && activity.TraceId == parent.TraceId)
                {
                    recorded.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        catalog.AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>())
            .Returns(outcome != "failed" ? Preset() : null);
        var sync = Substitute.For<IMetadataV2StyleGraphSync>();
        if (outcome == "reconciliation-pending")
        {
            sync.SyncLayerStylesAsync(StorageLayerId, Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException("private failure details")));
        }
        using var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider())
            .AddSingleton(catalog).AddSingleton(sync).AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        var executor = new StylePresetExecutor(services);
        var context = new OperationPolicyContext();
        var request = await executor.PrepareAsync(new OperationRequest
        {
            OperationId = StylePresetOperation.OperationId,
            Parameters = new Dictionary<string, string?>
            {
                ["serviceId"] = ServiceId,
                ["serviceLayerIndex"] = LayerIndex.ToString(CultureInfo.InvariantCulture),
                ["styleId"] = PresetStyleId,
            },
        }, context);
        if (outcome == "failed")
        {
            Func<Task> act = async () => { _ = await executor.SubmitAsync(request, context); };
            await act.Should().ThrowAsync<InvalidOperationException>();
        }
        else
        {
            (await executor.SubmitAsync(request, context)).Status.Should().Be(OperationHandleStatus.Completed);
        }
        var activity = recorded.Should().ContainSingle().Subject;
        activity.GetTagItem("service.id").Should().Be(ServiceId);
        activity.GetTagItem("layer.service_index").Should().Be(LayerIndex.ToString(CultureInfo.InvariantCulture));
        activity.GetTagItem("layer.id").Should().BeNull();
        activity.GetTagItem("style.id").Should().Be(PresetStyleId);
        activity.GetTagItem("storage.layer.id").Should().Be(StorageLayerId);
        activity.GetTagItem("operation.result").Should().Be(outcome);
        activity.Status.Should().Be(outcome == "applied" ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
        if (outcome != "applied")
        {
            activity.GetTagItem("error.type").Should().Be(typeof(InvalidOperationException).FullName);
            activity.StatusDescription.Should().NotContain("private failure details");
        }
    }

    // ---------------------------------------------------------------
    // render reflects the applied style (mock-level)
    // ---------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_ReflectsAppliedStyleInCaption()
    {
        // After apply_style_preset, the layer's primary style resolves to the
        // preset; render_map surfaces it so the applied style is observable.
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Preset() });

        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = Encoding.ASCII.GetBytes("PNGDATA"),
                ContentType = "image/png",
                Width = 256,
                Height = 256
            });

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[-10,-10,10,10] }""",
            new() { Catalog = catalog, Renderer = renderer });

        response!.Error.Should().BeNull();
        var content = response.Result!.Value.GetProperty("content").EnumerateArray().ToArray();
        var caption = content.First(b => b.GetProperty("type").GetString() == "text").GetProperty("text").GetString();
        caption.Should().Contain(PresetStyleId, "render_map reports each layer's effective (applied) style");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApplyStylePreset_ReturnsCanonicalOperationHandleMatchingOutputSchema()
    {
        // Terminal journey stage 4 joins the style change to its operation evidence, so the
        // tool must project the style.apply-preset OperationHandle the way
        // honua_publish_service does (operationInstanceId / correlationId / auditId).
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync(PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());
        catalog.AssociatePrimaryLayerAsync(StorageLayerId, PresetStyleId, Arg.Any<CancellationToken>()).Returns(Preset());

        var response = await DispatchAsync(
            ApplyStylePresetTool.ToolName,
            $$"""{ "serviceId": "{{ServiceId}}", "serviceLayerIndex": {{LayerIndex}}, "styleId": "{{PresetStyleId}}" }""",
            new() { Catalog = catalog });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("applied").GetBoolean().Should().BeTrue();
        structured.GetProperty("styleId").GetString().Should().Be(PresetStyleId);
        structured.GetProperty("status").GetString().Should().Be(nameof(OperationHandleStatus.Completed));
        structured.GetProperty("operationId").GetString().Should().Be(StylePresetOperation.OperationId);
        var operationInstanceId = structured.GetProperty("operationInstanceId").GetString();
        operationInstanceId.Should().NotBeNullOrWhiteSpace();
        structured.GetProperty("handleId").GetString().Should().Be(operationInstanceId);
        structured.GetProperty("correlationId").GetString().Should().NotBeNullOrWhiteSpace();
        structured.TryGetProperty("auditId", out _).Should().BeTrue("the audit identity is always projected, null only when no audit was written");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.ApplyStylePresetOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_PassesAppliedPresetToRendererAndReportsApplied()
    {
        const string fillStyle = """
            {"version":8,"sources":{},"layers":[{"id":"parcels","type":"fill","source":"s","paint":{"fill-color":"#ff0000","fill-opacity":1}}]}
            """;
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Preset() with { MapLibreStyleJson = fillStyle } });
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[-10,-10,10,10] }""",
            new() { Catalog = catalog, Renderer = renderer });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        captured.Should().ContainSingle();
        captured[0].AppliedStyleJsonByLayerId.Should().NotBeNull(
            "the applied catalog style must reach the renderer, not only the caption");
        captured[0].AppliedStyleJsonByLayerId![StorageLayerId].Should().Be(fillStyle);
        var resolvedLayer = captured[0].ResolvedLayers.Should().ContainSingle().Which;
        (resolvedLayer.LayerId, resolvedLayer.ResourceId).Should().Be((StorageLayerId, ResourceId));
        resolvedLayer.Source.Should().NotBeNull("the renderer reads a source-backed layer through its publication");
        resolvedLayer.Source!.Value.StorageLayerId.Should().Be(StorageLayerId);
        resolvedLayer.Source.Value.Snapshot.Should().NotBeNull();

        var layer = result.GetProperty("structuredContent").GetProperty("layers")[0];
        layer.GetProperty("styleId").GetString().Should().Be(PresetStyleId);
        layer.GetProperty("styleRendering").GetString().Should().Be(AppliedStyleRenderSupport.Applied);
        layer.TryGetProperty("unsupportedStyleConstructs", out _).Should().BeFalse();
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_UnsupportedAppliedConstructs_AreReportedNotSilentlyDefaulted()
    {
        const string mixedStyle = """
            {"version":8,"sources":{},"layers":[
              {"id":"parcels","type":"fill","source":"s","paint":{"fill-color":"#00ff00"}},
              {"id":"labels","type":"symbol","source":"s","layout":{"text-field":"{name}"}},
              {"id":"dots","type":"circle","source":"s","paint":{"circle-color":"#0000ff"}}
            ]}
            """;
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Preset() with { MapLibreStyleJson = mixedStyle } });
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[-10,-10,10,10] }""",
            new() { Catalog = catalog, Renderer = renderer });

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        captured[0].AppliedStyleJsonByLayerId![StorageLayerId].Should().Be(mixedStyle,
            "the drawable part of the applied style still renders instead of the stored default");
        var layer = result.GetProperty("structuredContent").GetProperty("layers")[0];
        layer.GetProperty("styleRendering").GetString().Should().Be(AppliedStyleRenderSupport.UnsupportedStyleConstruct);
        var constructs = layer.GetProperty("unsupportedStyleConstructs").EnumerateArray()
            .Select(item => item.GetString()).ToArray();
        constructs.Should().HaveCount(2);
        constructs.Should().Contain(item => item!.Contains("'labels'") && item.Contains("'symbol'"));
        constructs.Should().Contain(item => item!.Contains("'dots'") && item.Contains("polygon"));
        var caption = result.GetProperty("content").EnumerateArray()
            .First(block => block.GetProperty("type").GetString() == "text").GetProperty("text").GetString();
        caption.Should().Contain("unsupported-style-construct");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_NoAppliedStyle_RendersStoredDefaultAndSaysSo()
    {
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<StyleCatalogRecord>());
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[-10,-10,10,10] }""",
            new() { Catalog = catalog, Renderer = renderer });

        response!.Error.Should().BeNull();
        captured[0].AppliedStyleJsonByLayerId.Should().BeNull();
        var layer = response.Result!.Value.GetProperty("structuredContent").GetProperty("layers")[0];
        layer.GetProperty("styleRendering").GetString().Should().Be(AppliedStyleRenderSupport.Default);
        StructuredContentShouldMatchOutputSchema(response.Result!.Value, McpToolOutputSchemas.RenderMapOutputSchema);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(MetadataV2GeometryType.Point, "{\"layers\":[{\"id\":\"p\",\"type\":\"circle\",\"paint\":{\"circle-color\":\"#f00\",\"circle-radius\":4,\"circle-stroke-width\":1}}]}", null)]
    [InlineData(MetadataV2GeometryType.Polygon, "[{\"id\":\"a\",\"type\":\"fill\",\"paint\":{\"fill-color\":\"#f00\",\"fill-opacity\":0.5}},{\"id\":\"b\",\"type\":\"line\",\"paint\":{\"line-width\":2},\"layout\":{\"line-cap\":\"round\",\"visibility\":\"visible\"}}]", null)]
    [InlineData(MetadataV2GeometryType.LineString, "{\"id\":\"l\",\"type\":\"line\",\"paint\":{\"line-color\":\"#00f\",\"line-dasharray\":[2,1]}}", null)]
    [InlineData(MetadataV2GeometryType.Polygon, "{\"layers\":[{\"id\":\"a\",\"type\":\"fill\",\"paint\":{\"fill-color\":\"#f00\",\"fill-pattern\":\"hatch\"}}]}", "paint property 'fill-pattern'")]
    [InlineData(MetadataV2GeometryType.LineString, "{\"layers\":[{\"id\":\"l\",\"type\":\"line\",\"paint\":{\"line-color\":\"#00f\",\"line-gradient\":[\"interpolate\",[\"linear\"],[\"line-progress\"],0,\"blue\",1,\"red\"]}}]}", "paint property 'line-gradient'")]
    [InlineData(MetadataV2GeometryType.Polygon, "{\"layers\":[{\"id\":\"a\",\"type\":\"fill\",\"paint\":{\"fill-color\":\"#f00\",\"fill-translate\":[2,2]}}]}", "paint property 'fill-translate'")]
    [InlineData(MetadataV2GeometryType.Point, "{\"layers\":[{\"id\":\"p\",\"type\":\"circle\",\"paint\":{\"circle-color\":\"#f00\",\"circle-blur\":1}}]}", "paint property 'circle-blur'")]
    [InlineData(MetadataV2GeometryType.Point, "{\"layers\":[{\"id\":\"p\",\"type\":\"circle\",\"paint\":{\"circle-color\":\"#f00\"},\"layout\":{\"circle-sort-key\":1}}]}", "layout property 'circle-sort-key'")]
    [InlineData(MetadataV2GeometryType.Polygon, "{\"layers\":[{\"id\":\"a\",\"type\":\"fill\"}]}", "has no paint properties")]
    [InlineData(MetadataV2GeometryType.Point, "{\"layers\":[{\"id\":\"h\",\"type\":\"heatmap\",\"paint\":{}}]}", "type 'heatmap'")]
    [InlineData(MetadataV2GeometryType.Point, "{\"layers\":[{\"id\":\"i\",\"type\":\"symbol\",\"layout\":{\"icon-image\":\"pin\",\"icon-size\":1.2},\"paint\":{\"icon-color\":\"#f00\"}}]}", null)]
    [InlineData(MetadataV2GeometryType.Point, "{\"layers\":[{\"id\":\"lbl\",\"type\":\"symbol\",\"layout\":{\"text-field\":\"name\"}}]}", "type 'symbol'")]
    [InlineData(MetadataV2GeometryType.Point, "{\"version\":8,\"layers\":[]}", "nothing was drawn")]
    [InlineData(MetadataV2GeometryType.Point, "not json", "nothing was drawn")]
    [Operation(Operations.Render)]
    public void AppliedStyleRenderSupport_ClassifiesRasterizableConstructs(
        MetadataV2GeometryType geometryType, string styleJson, string? expectedUnsupported)
    {
        var unsupported = AppliedStyleRenderSupport.FindUnsupportedConstructs(styleJson, geometryType);
        if (expectedUnsupported is null)
        {
            unsupported.Should().BeEmpty("every construct of the style is drawn, so the render reports 'applied'");
        }
        else
        {
            unsupported.Should().ContainSingle().Which.Should().Contain(expectedUnsupported);
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_ZeroLayerAppliedStyle_IsForwardedAndReportedNotDrawn()
    {
        const string emptyStyle = """{"version":8,"layers":[]}""";
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Preset() with { MapLibreStyleJson = emptyStyle } });
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[-10,-10,10,10] }""",
            new() { Catalog = catalog, Renderer = renderer });

        response!.Error.Should().BeNull();
        captured[0].AppliedStyleJsonByLayerId![StorageLayerId].Should().Be(emptyStyle,
            "the renderer must receive the empty applied style so it draws nothing instead of the stored default");
        var layer = response.Result!.Value.GetProperty("structuredContent").GetProperty("layers")[0];
        layer.GetProperty("styleRendering").GetString().Should().Be(AppliedStyleRenderSupport.UnsupportedStyleConstruct);
        layer.GetProperty("unsupportedStyleConstructs")[0].GetString().Should().Contain("nothing was drawn");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_RasterBeneathVector_RendersBothInOrder()
    {
        var graph = BuildMixedRasterVectorGraph();
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":1},{"serviceId":"{{ServiceId}}","serviceLayerIndex":0}], "bbox":[-10,-10,10,10] }""",
            new() { Renderer = renderer, GraphProvider = graph });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        captured.Should().ContainSingle();
        captured[0].ResolvedLayers!.Select(static layer => layer.LayerId)
            .Should().Equal(StorageLayerId + 1, StorageLayerId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_RasterAboveVector_IsRefusedBeforeRendering()
    {
        var graph = BuildMixedRasterVectorGraph();
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":0},{"serviceId":"{{ServiceId}}","serviceLayerIndex":1}], "bbox":[-10,-10,10,10] }""",
            new() { Renderer = renderer, GraphProvider = graph });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.ToString());
        result.ToString().Should().Contain("beneath vector feature layers");
        captured.Should().BeEmpty("a raster coverage above a vector layer cannot preserve the requested order");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_ZeroFeaturesAndOutOfRangeBbox_ReportsBlankAndCrsWarning()
    {
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = [137, 80, 78, 71, 13, 10, 26, 10],
                ContentType = "image/png",
                Width = 64,
                Height = 64,
                LayerFeatureCounts = [0]
            });

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}], "bbox":[500000,500000,600000,600000], "bboxSrid":4326 }""",
            new() { Renderer = renderer });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("isBlank").GetBoolean().Should().BeTrue();
        structured.GetProperty("layers")[0].GetProperty("featureCount").GetInt32().Should().Be(0);
        var warnings = structured.GetProperty("warnings").EnumerateArray().Select(static w => w.GetString()).ToArray();
        warnings.Should().Contain(w => w != null && w.Contains("blank", StringComparison.OrdinalIgnoreCase));
        warnings.Should().Contain(w => w != null && w.Contains("wrong CRS", StringComparison.OrdinalIgnoreCase));
    }

    private static TestMetadataV2GraphProvider BuildMixedRasterVectorGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource(ResourceId, "Parcels Dataset", spatial: new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Polygon,
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
            })
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddResource("res-dem", "Elevation", type: MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("bind-dem", "res-dem", "raster.dem", storageLayerId: StorageLayerId + 1)
            .AddService(ServiceId, ServiceName)
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: 0, storageBindingId: "bind-parcels")
            .AddPublication("pub-dem", ServiceId, "res-dem", layerIndex: 1, storageBindingId: "bind-dem")
            .BuildProvider();

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_SharedStorageLayerWithDifferentResources_IsRefused()
    {
        var spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
        };
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(ResourceId, "Parcels Dataset", spatial: spatial)
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddResource("res-parcels-view", "Parcels view", spatial: spatial)
            .AddStorageBinding("bind-parcels-view", "res-parcels-view", "public.parcels_view", storageLayerId: StorageLayerId)
            .AddService(ServiceId, ServiceName)
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: 0, storageBindingId: "bind-parcels")
            .AddPublication("pub-parcels-view", ServiceId, "res-parcels-view", layerIndex: 1, storageBindingId: "bind-parcels-view")
            .BuildProvider();
        var renderer = RendererReturningPng(out var captured);

        var response = await DispatchAsync(
            RenderMapTool.ToolName,
            $$"""{ "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":0},{"serviceId":"{{ServiceId}}","serviceLayerIndex":1}], "bbox":[-10,-10,10,10] }""",
            new() { Renderer = renderer, GraphProvider = graph });

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.ToString());
        result.ToString().Should().Contain("same storage layer");
        captured.Should().BeEmpty();
    }

    private static IRasterMapRenderer RendererReturningPng(out List<MapRenderRequest> captured)
    {
        var requests = new List<MapRenderRequest>();
        captured = requests;
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Do<MapRenderRequest>(requests.Add), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = Encoding.ASCII.GetBytes("PNGDATA"),
                ContentType = "image/png",
                Width = 256,
                Height = 256
            });
        return renderer;
    }

    private static void StructuredContentShouldMatchOutputSchema(JsonElement result, JsonElement outputSchema)
    {
        var schema = JSchema.Parse(outputSchema.GetRawText());
        var payload = JToken.Parse(result.GetProperty("structuredContent").GetRawText());
        payload.IsValid(schema, out IList<string> errors).Should().BeTrue(
            "structuredContent must match the advertised outputSchema. Errors: {0}",
            string.Join("; ", errors));
    }

    // ---------------------------------------------------------------
    // harness
    // ---------------------------------------------------------------

    private sealed record StyleDispatchOptions
    {
        public IStyleCatalog? Catalog { get; init; }
        public IMetadataV2StyleGraphSync? GraphSync { get; init; }
        public IRasterMapRenderer? Renderer { get; init; }
        public bool AdminAuthorized { get; init; } = true;
        public bool ApprovalRequired { get; init; }
        public PolicyDecisionKind PolicyDecision { get; init; } = PolicyDecisionKind.Allow;
        public IOperationApprovalBridge? ApprovalBridge { get; init; }
        public bool IncludeApprovalRuntime { get; init; } = true;
        public bool IncludeOperationRuntime { get; init; } = true;
        public ILicenseEntitlementService? License { get; init; }
        public OperationPolicyOptions? PolicyOptions { get; init; }
        public IOperationInstanceStore? InstanceStore { get; init; }
        public TestMetadataV2GraphProvider? GraphProvider { get; init; }
        public bool IncludeGraphSyncRuntime { get; init; } = true;
        public IOgcStyleProjection? Projection { get; init; }
        public ClaimsPrincipal? Caller { get; init; }
        public string? RequestPath { get; init; }
    }

    private async Task<McpJsonRpcResponse?> DispatchAsync(
        string toolName,
        string argumentsJson,
        StyleDispatchOptions? dispatchOptions = null)
    {
        var options = dispatchOptions ?? new StyleDispatchOptions();
        var surface = new McpDataAccessSurface(
            [
                new GetStyleTool(_jobService, NullLogger<GetStyleTool>.Instance),
                new ApplyStylePresetTool(_jobService, NullLogger<ApplyStylePresetTool>.Instance),
                new RenderMapTool(NullLogger<RenderMapTool>.Instance),
            ],
            [],
            NullLogger<McpDataAccessSurface>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(options.AdminAuthorized ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        services.AddSingleton(authorization);
        var approval = Substitute.For<IOperatorApprovalEvaluator>();
        approval.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(options.ApprovalRequired ? ApprovalRequirement.Required("operator.publish") : ApprovalRequirement.NotRequired());
        services.AddSingleton(new OperatorApprovalGate(
            Substitute.For<IOperatorAuthorizationEvaluator>(), approval, NullLogger<OperatorApprovalGate>.Instance));
        var graph = options.GraphProvider ?? BuildGraphProvider();
        var styleCatalog = options.Catalog ?? Substitute.For<IStyleCatalog>();
        services.AddSingleton<IMetadataV2GraphProvider>(graph);
        services.AddSingleton(styleCatalog);
        services.AddSingleton(options.Projection ?? new OgcStyleProjection(
            graph,
            Substitute.For<ILayerStyleService>(),
            Substitute.For<ILayerStyleCatalog>(),
            Substitute.For<IGeoServicesStyleConverter>(),
            styleCatalog));
        services.AddSingleton(options.GraphSync ?? Substitute.For<IMetadataV2StyleGraphSync>());
        services.AddSingleton(options.Renderer ?? Substitute.For<IRasterMapRenderer>());

        // render_map's default result is an artifact reference stored through the
        // shared temp-file pipeline; stub it so the href path resolves in tests.
        var temporaryFileService = Substitute.For<ITemporaryFileService>();
        temporaryFileService
            .StoreTemporaryFileAsync(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<ClaimsPrincipal?>(),
                Arg.Any<CancellationToken>())
            .Returns("/temp/rendered-map.png");
        services.AddSingleton(temporaryFileService);

        if (options.License is not null)
        {
            services.AddSingleton(options.License);
        }
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOperationInvoker>(provider => new OperationDispatcher(
            new OperationCatalog([new ServerOperationDescriptorProvider()], TimeProvider.System),
            [new StylePresetExecutor(provider)],
            new ConfigurableOperationPolicyDecisionPoint(Options.Create(options.PolicyOptions ?? new OperationPolicyOptions
            {
                Enabled = true,
                DefaultDecision = options.PolicyDecision,
            })),
            TimeProvider.System, approvalBridge: options.ApprovalBridge, instanceStore: options.InstanceStore));

        if (!options.IncludeApprovalRuntime)
        {
            services.RemoveAll<OperatorApprovalGate>();
        }
        if (!options.IncludeOperationRuntime)
        {
            services.RemoveAll<IOperationInvoker>();
        }
        if (!options.IncludeGraphSyncRuntime)
        {
            services.RemoveAll<IMetadataV2StyleGraphSync>();
        }

        var context = McpTestFactory.AuthenticatedHttpContext();
        if (options.Caller is not null)
        {
            context.User = options.Caller;
        }
        if (!string.IsNullOrWhiteSpace(options.RequestPath))
        {
            context.Request.Path = options.RequestPath;
        }
        context.RequestServices = services.BuildServiceProvider();

        return await surface.DispatchAsync(context, ToolCall("style-1", toolName, argumentsJson), CancellationToken.None);
    }

    private static TestMetadataV2GraphProvider BuildGraphProvider(
        int storageLayerId = StorageLayerId,
        string resourceId = ResourceId,
        string publicationId = "pub-parcels",
        string storageBindingId = "bind-parcels",
        bool useFallbackBinding = false, string? publicationBindingId = null)
    {
        var spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
            Bbox = new MetadataV2Bbox { West = -10, South = -10, East = 10, North = 10 }
        };

        return new TestMetadataV2GraphBuilder()
            .AddResource(resourceId, "Parcels Dataset", spatial: spatial)
            .AddStorageBinding(storageBindingId, resourceId, "public.parcels", storageLayerId: storageLayerId)
            .AddService(ServiceId, ServiceName)
            .AddPublication(publicationId, ServiceId, resourceId, layerIndex: LayerIndex, storageBindingId: useFallbackBinding ? publicationBindingId : storageBindingId)
            .BuildProvider();
    }

    private static McpJsonRpcRequest ToolCall(string id, string toolName, string argumentsJson) => new()
    {
        JsonRpc = "2.0",
        Id = JsonString(id),
        Method = "tools/call",
        Params = Json($$"""
            {"name":"{{toolName}}","arguments":{{argumentsJson}}}
            """)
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
}
