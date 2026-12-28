// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.SceneTools;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpSceneDeliveryPolicyTests
{
    private static readonly SceneCatalogEntry EnterpriseBuildings = new()
    {
        Id = "enterprise-buildings",
        Name = "Enterprise Buildings",
        Description = "3D building models",
        ServingFormat = SceneServingFormat.ThreeDTiles,
        ContentKind = SceneContentKind.Buildings,
        Extent = new SceneExtent(-157.87, 21.29, -157.84, 21.32),
    };

    private static readonly SceneCatalogEntry OpenBuildings = new()
    {
        Id = "open-buildings",
        Name = "Open Buildings",
        Description = "Community 3D building models",
        ServingFormat = SceneServingFormat.ThreeDTiles,
        ContentKind = SceneContentKind.Buildings,
        Extent = new SceneExtent(-157.87, 21.29, -157.84, 21.32),
    };

    [UnitTest]
    public async Task SceneGetTool_WhenEditionGateNotSatisfied_WithholdsTilesetCapabilitiesAndResolveLink()
    {
        var reader = McpSceneToolTests.BuildReader([EnterpriseBuildings]);
        var tool = new SceneGetTool(McpSceneToolTests.BuildJobService(), NullLogger<SceneGetTool>.Instance);
        var registration = McpSceneToolTests.BuildRegistration(EnterpriseBuildings.Id, editionGate: "enterprise");
        var license = McpSceneToolTests.BuildLicense(HonuaEdition.Community, LicenseValidationState.Valid);

        using var args = JsonDocument.Parse("""{"sceneId":"enterprise-buildings"}""");
        var context = McpSceneToolTests.CreateHttpContext(
            reader,
            ["viewer"],
            new McpSceneToolTests.SceneToolContextOptions(Registration: registration, License: license));
        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.StructuredContent!.Value.GetRawText());
        var root = doc.RootElement;

        root.GetProperty("id").GetString().Should().Be("enterprise-buildings");
        root.TryGetProperty("tileset", out _).Should().BeFalse();
        root.GetProperty("capabilities").GetArrayLength().Should().Be(0);
        var rels = root.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()).ToArray();
        rels.Should().ContainSingle().Which.Should().Be("self");
    }

    [UnitTest]
    public async Task SceneGetTool_WhenThreeDTilesCapabilityDisabled_WithholdsTilesetCapabilitiesAndResolveLink()
    {
        var reader = McpSceneToolTests.BuildReader([OpenBuildings]);
        var tool = new SceneGetTool(McpSceneToolTests.BuildJobService(), NullLogger<SceneGetTool>.Instance);

        using var args = JsonDocument.Parse("""{"sceneId":"open-buildings"}""");
        var context = McpSceneToolTests.CreateHttpContext(
            reader,
            ["viewer"],
            new McpSceneToolTests.SceneToolContextOptions(EnabledCapabilities: []));
        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.StructuredContent!.Value.GetRawText());
        var root = doc.RootElement;

        root.TryGetProperty("tileset", out _).Should().BeFalse();
        root.GetProperty("capabilities").GetArrayLength().Should().Be(0);
        root.GetProperty("links").EnumerateArray().Should().NotContain(l => l.GetProperty("rel").GetString() == "resolve");
    }

    [UnitTest]
    public async Task SceneGetTool_WhenEditionGateSatisfied_EmitsTilesetCapabilitiesAndResolveLink()
    {
        var reader = McpSceneToolTests.BuildReader([EnterpriseBuildings]);
        var tool = new SceneGetTool(McpSceneToolTests.BuildJobService(), NullLogger<SceneGetTool>.Instance);
        var registration = McpSceneToolTests.BuildRegistration(EnterpriseBuildings.Id, editionGate: "enterprise");
        var license = McpSceneToolTests.BuildLicense(HonuaEdition.Enterprise, LicenseValidationState.Valid);

        using var args = JsonDocument.Parse("""{"sceneId":"enterprise-buildings"}""");
        var context = McpSceneToolTests.CreateHttpContext(
            reader,
            ["viewer"],
            new McpSceneToolTests.SceneToolContextOptions(Registration: registration, License: license));
        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.StructuredContent!.Value.GetRawText());
        var root = doc.RootElement;

        root.GetProperty("tileset").GetProperty("url").GetString().Should().EndWith("/scenes/enterprise-buildings/tileset.json");
        root.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).Should().Contain("3d-tiles");
        root.GetProperty("links").EnumerateArray().Should().Contain(l => l.GetProperty("rel").GetString() == "resolve");
    }

    [UnitTest]
    public async Task SceneListTool_WhenEditionGateNotSatisfied_WithholdsOnlyGatedSceneTilesetUrlAndCapabilities()
    {
        var reader = McpSceneToolTests.BuildReader([EnterpriseBuildings, OpenBuildings]);
        var tool = new SceneListTool(McpSceneToolTests.BuildJobService(), NullLogger<SceneListTool>.Instance);
        var registration = BuildRegistrations(new Dictionary<string, string?>
        {
            [EnterpriseBuildings.Id] = "pro",
            [OpenBuildings.Id] = null,
        });
        var license = McpSceneToolTests.BuildLicense(HonuaEdition.Community, LicenseValidationState.Valid);

        var context = McpSceneToolTests.CreateHttpContext(
            reader,
            ["viewer"],
            new McpSceneToolTests.SceneToolContextOptions(Registration: registration, License: license));
        var result = await tool.InvokeAsync(context, arguments: null, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.StructuredContent!.Value.GetRawText());
        var scenes = doc.RootElement.GetProperty("scenes").EnumerateArray().ToArray();

        scenes.Should().HaveCount(2);
        var gated = scenes.Single(s => s.GetProperty("id").GetString() == EnterpriseBuildings.Id);
        gated.TryGetProperty("tilesetUrl", out _).Should().BeFalse();
        gated.GetProperty("capabilities").GetArrayLength().Should().Be(0);

        var open = scenes.Single(s => s.GetProperty("id").GetString() == OpenBuildings.Id);
        open.GetProperty("tilesetUrl").GetString().Should().EndWith("/scenes/open-buildings/tileset.json");
        open.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).Should().Contain("3d-tiles");
    }

    [UnitTest]
    public async Task SceneListTool_WhenThreeDTilesCapabilityDisabled_WithholdsSceneBackedTilesetUrlAndCapabilities()
    {
        var reader = McpSceneToolTests.BuildReader([OpenBuildings]);
        var tool = new SceneListTool(McpSceneToolTests.BuildJobService(), NullLogger<SceneListTool>.Instance);

        var context = McpSceneToolTests.CreateHttpContext(
            reader,
            ["viewer"],
            new McpSceneToolTests.SceneToolContextOptions(EnabledCapabilities: []));
        var result = await tool.InvokeAsync(context, arguments: null, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.StructuredContent!.Value.GetRawText());
        var scene = doc.RootElement.GetProperty("scenes").EnumerateArray().Should().ContainSingle().Subject;

        scene.TryGetProperty("tilesetUrl", out _).Should().BeFalse();
        scene.GetProperty("capabilities").GetArrayLength().Should().Be(0);
    }

    [UnitTest]
    public async Task SceneListTool_WhenEntitlementGateActive_EmitsTilesetUrlAndCapabilities()
    {
        var reader = McpSceneToolTests.BuildReader([EnterpriseBuildings]);
        var tool = new SceneListTool(McpSceneToolTests.BuildJobService(), NullLogger<SceneListTool>.Instance);
        var registration = McpSceneToolTests.BuildRegistration(EnterpriseBuildings.Id, editionGate: "serve.3d-tiles-scene");
        var license = McpSceneToolTests.BuildLicense(
            HonuaEdition.Pro,
            LicenseValidationState.Valid,
            ["serve.3d-tiles-scene"]);

        var context = McpSceneToolTests.CreateHttpContext(
            reader,
            ["viewer"],
            new McpSceneToolTests.SceneToolContextOptions(Registration: registration, License: license));
        var result = await tool.InvokeAsync(context, arguments: null, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.StructuredContent!.Value.GetRawText());
        var scene = doc.RootElement.GetProperty("scenes").EnumerateArray().Should().ContainSingle().Subject;

        scene.GetProperty("tilesetUrl").GetString().Should().EndWith("/scenes/enterprise-buildings/tileset.json");
        scene.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).Should().Contain("3d-tiles");
    }

    private static ISceneRegistrationService BuildRegistrations(Dictionary<string, string?> editionGates)
    {
        var registration = Substitute.For<ISceneRegistrationService>();
        registration.GetBySceneIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var id = call.Arg<string>();
                return editionGates.TryGetValue(id, out var gate)
                    ? new SceneDatasetRecord
                    {
                        Id = id,
                        Name = id,
                        AssetRoot = "/tmp/scenes",
                        CreatedBy = "test",
                        EditionGate = gate,
                    }
                    : null;
            });
        return registration;
    }
}
