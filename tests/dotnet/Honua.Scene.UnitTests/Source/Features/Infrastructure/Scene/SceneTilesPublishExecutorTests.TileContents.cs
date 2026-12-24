// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

// What the generated tiles hold: every feature once, in bounded tiles, and whether I3S can serve them.
public sealed partial class SceneTilesPublishExecutorTests
{
    private const int ExtrudedSquareVertices = 36;
    private const int I3sMeshVertexLimit = 250_000;

    [UnitTest]
    public async Task Execute_DenseClusterWithOneDistantFeature_WritesEveryFeatureOnceInBoundedLeafTiles()
    {
        const int maxFeaturesPerTile = 50;
        _metadataProvider.SetGraph(BuildSceneGraph(fields: _extrusionFields));
        _featureSource.Features = [.. BuildingGrid(400), BuildingAt(401, 10.0, 60.0)];

        var outcome = await BuildExecutor(new SceneGenerationServerOptions
        {
            OutputRoot = _outputRoot,
            LodFeatureThreshold = 100,
            MaxFeaturesPerTile = maxFeaturesPerTile,
            InteriorSampleCount = 10
        }).RunDirectAsync(BuildIntent(sceneId: "distant-feature"), CancellationToken.None);

        var leaves = await ReadLeafTileFeatureIdsAsync(outcome.Result.AssetRoot);
        leaves.Should().OnlyContain(ids => ids.Count <= maxFeaturesPerTile);
        leaves.SelectMany(static ids => ids).Order().Should().Equal(Enumerable.Range(1, 401).Select(static id => (long)id));
    }

    [UnitTest]
    public async Task Execute_ExtrusionFieldInAnotherLetterCase_UsesTheFieldsHeights()
    {
        _metadataProvider.SetGraph(BuildSceneGraph(
            new MetadataV2ExtrusionInfo { HeightField = "HEIGHT", BaseHeightField = "Base", DefaultHeight = 1 },
            fields: [.. _extrusionFields, new MetadataV2Field { Name = "base", Type = MetadataV2FieldType.Double }]));
        _featureSource.Features =
        [
            FootprintWithHeight(1, 0) with { Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["height"] = 30.0, ["base"] = 12.0 } }
        ];

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "letter-case"), CancellationToken.None);

        var (minHeight, maxHeight) = await ReadRootRegionHeightsAsync(outcome.Result.AssetRoot);
        minHeight.Should().BeApproximately(12.0, 1e-6);
        maxHeight.Should().BeApproximately(42.0, 1e-6);
    }

    [UnitTest]
    public async Task Execute_PointLayerWithEmptyPoints_LeavesThemOutAndSaysHowMany()
    {
        _metadataProvider.SetGraph(BuildSceneGraph(fields: _extrusionFields));
        _featureSource.Features =
        [
            PointFeature(1, new SceneVertex(-122.41, 37.77, 5)),
            PointFeature(2, _emptyPoint),
            PointFeature(3, new SceneVertex(-122.42, 37.78, 6), _emptyPoint),
            PointFeature(4)
        ];

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "empty-points"), CancellationToken.None);

        outcome.Result.Summary.FeatureCount.Should().Be(2);
        outcome.Result.Warnings.Should().Contain(warning =>
            warning.StartsWith("3 feature(s) have empty or non-finite coordinates", StringComparison.Ordinal));
        using var tile = JsonDocument.Parse(ExtractJsonChunk(await ReadFirstTileAsync(outcome.Result.AssetRoot)));
        tile.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt32().Should().Be(2);
    }

    [UnitTest]
    public async Task Execute_OnlyEmptyPoints_IsRefusedAsAnInvalidRequest()
    {
        _metadataProvider.SetGraph(BuildSceneGraph(fields: _extrusionFields));
        _featureSource.Features = [PointFeature(1, _emptyPoint)];

        var act = () => _executor.RunDirectAsync(BuildIntent(sceneId: "only-empty"), CancellationToken.None);

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Execute_MoreBuildingsThanOneI3sMeshHolds_SplitsTheTilesSoI3sServesEveryBuilding()
    {
        const int buildings = (I3sMeshVertexLimit / ExtrudedSquareVertices) + 1;
        _metadataProvider.SetGraph(BuildSceneGraph(new MetadataV2ExtrusionInfo { HeightField = "height" }, fields: _extrusionFields));
        _featureSource.Features = BuildingGrid(buildings);
        await using var services = ServicesWithI3sOn();

        var outcome = await BuildExecutor(services).RunDirectAsync(BuildIntent(sceneId: "many-buildings"), CancellationToken.None);

        outcome.Result.Summary.TileCount.Should().BeGreaterThan(1);
        outcome.Result.Warnings.Should().NotContain(warning => warning.Contains("I3S", StringComparison.Ordinal));
        (await ReadLeafTileFeatureIdsAsync(outcome.Result.AssetRoot)).SelectMany(static ids => ids).Order()
            .Should().Equal(Enumerable.Range(1, buildings).Select(static id => (long)id));
    }

    [UnitTest]
    public async Task Execute_FewDetailedBuildingsOverOneI3sMesh_SplitsTheTilesSoI3sServesEveryBuilding()
    {
        const int buildings = 1_500;
        const int corners = 20;
        _metadataProvider.SetGraph(BuildSceneGraph(new MetadataV2ExtrusionInfo { HeightField = "height" }, fields: _extrusionFields));
        _featureSource.Features = [.. BuildingGrid(buildings).Select(building => WithRoundFootprint(building, corners))];
        await using var services = ServicesWithI3sOn();

        var outcome = await BuildExecutor(services).RunDirectAsync(BuildIntent(sceneId: "detailed-buildings"), CancellationToken.None);

        outcome.Result.Warnings.Should().NotContain(warning => warning.Contains("I3S", StringComparison.Ordinal));
        (await ReadLeafTileFeatureIdsAsync(outcome.Result.AssetRoot)).SelectMany(static ids => ids).Order()
            .Should().Equal(Enumerable.Range(1, buildings).Select(static id => (long)id));
    }

    [UnitTest]
    public async Task Execute_BuildingMissingAHeightAtOneVertex_StandsOnItsLowestVertex()
    {
        _metadataProvider.SetGraph(BuildSceneGraph(new MetadataV2ExtrusionInfo { HeightField = "height" }, fields: _extrusionFields));
        var building = BuildingAt(1, -122.4, 37.7);
        var ring = building.Geometry.Vertices.Select((vertex, index) => vertex with { Height = index == 2 ? double.NaN : 7.0 }).ToArray();
        _featureSource.Features = [building with { Geometry = building.Geometry with { Vertices = ring } }];

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "missing-height"), CancellationToken.None);

        outcome.Result.Summary.FeatureCount.Should().Be(1);
        outcome.Result.Warnings.Should().Contain(warning => warning.StartsWith("1 feature(s) have empty", StringComparison.Ordinal));
        var (minHeight, maxHeight) = await ReadRootRegionHeightsAsync(outcome.Result.AssetRoot);
        minHeight.Should().BeApproximately(7.0, 1e-6);
        maxHeight.Should().BeApproximately(17.0, 1e-6);
    }

    [UnitTest]
    public async Task Execute_SceneOverTheI3sSceneLimit_WarnsWithTheReason()
    {
        await using var services = ServicesWithI3sOn();

        var warnings = await PublishSceneOverTheI3sSceneLimitAsync(services);

        warnings.Should().ContainSingle(warning =>
            warning.Contains("not available as I3S", StringComparison.Ordinal)
            && warning.Contains("500,000", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task Execute_SceneOverTheI3sSceneLimitWhileI3sIsOff_DoesNotMentionI3s()
    {
        await using var services = ServicesWithI3sOff();

        var warnings = await PublishSceneOverTheI3sSceneLimitAsync(services);

        warnings.Should().NotContain(warning => warning.Contains("I3S", StringComparison.Ordinal));
    }

    private async Task<IReadOnlyList<string>> PublishSceneOverTheI3sSceneLimitAsync(ServiceProvider services)
    {
        const int buildings = (2 * I3sMeshVertexLimit / ExtrudedSquareVertices) + 1;
        _metadataProvider.SetGraph(BuildSceneGraph(new MetadataV2ExtrusionInfo { HeightField = "height" }, fields: _extrusionFields));
        _featureSource.Features = BuildingGrid(buildings);

        var outcome = await BuildExecutor(services).RunDirectAsync(BuildIntent(sceneId: "too-many-buildings"), CancellationToken.None);

        return [.. outcome.Result.Warnings];
    }

    [UnitTest]
    public async Task Execute_PointScene_WarnsThatI3sCannotServeIt()
    {
        _metadataProvider.SetGraph(BuildSceneGraph(fields: _extrusionFields));
        _featureSource.Features = [PointFeature(1, new SceneVertex(-122.41, 37.77, 5))];
        await using var services = ServicesWithI3sOn();

        var outcome = await BuildExecutor(services).RunDirectAsync(BuildIntent(sceneId: "points"), CancellationToken.None);

        outcome.Result.Warnings.Should().ContainSingle(warning =>
            warning.Contains("not available as I3S", StringComparison.Ordinal)
            && warning.Contains("point", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task Execute_SymbologyColor_IsTheSameSrgbColorWhenI3sServesIt()
    {
        var authored = new Symbology3DColor(128, 1, 40);
        _metadataProvider.SetGraph(BuildSceneGraph(symbology: new Symbology3D { DefaultColor = authored }, fields: _extrusionFields));
        _featureSource.Features = [BuildingAt(1, -122.4, 37.7)];

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "colors"), CancellationToken.None);

        using var provider = new HostedI3sSceneResourceProvider(TimeProvider.System, NullLogger<HostedI3sSceneResourceProvider>.Instance);
        var availability = await provider.GetResourcesAsync(
            new SceneDataset { Id = "colors", Name = "colors", AssetRoot = outcome.Result.AssetRoot }, CancellationToken.None);
        var geometry = availability.Resources!.Nodes.Values.Single().Geometry;
        const int bytesBeforeColorPerVertex = 12 + 12 + 8 + 8;
        geometry.Buffer.AsSpan(8 + (geometry.VertexCount * bytesBeforeColorPerVertex), 4).ToArray()
            .Should().Equal(authored.Red, authored.Green, authored.Blue, 255);
    }

    private static readonly SceneVertex _emptyPoint = new(double.NaN, double.NaN, null);

    private static ServiceProvider ServicesWithI3sOn() => ServicesWithI3sFlag("true");

    private static ServiceProvider ServicesWithI3sOff() => ServicesWithI3sFlag("false");

    private static ServiceProvider ServicesWithI3sFlag(string enabled)
        => new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection([new("Capabilities:Experimental:serve.i3s-scene:Enabled", enabled)])
                .Build())
            .AddSingleton<II3sSceneResourceProvider>(new HostedI3sSceneResourceProvider(TimeProvider.System, NullLogger<HostedI3sSceneResourceProvider>.Instance))
            .BuildServiceProvider();

    private static SceneFeature PointFeature(long id, params SceneVertex[] vertices) => new()
    {
        Id = id,
        Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Point, Vertices = vertices },
        Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["objectid"] = id, ["name"] = "sensor" }
    };

    private static List<SceneFeature> BuildingGrid(int count)
    {
        const int columns = 128;
        const double spacing = 0.0005;
        return [.. Enumerable.Range(0, count).Select(index =>
            BuildingAt(index + 1, -122.4 + (index % columns * spacing), 37.7 + (index / columns * spacing)))];
    }

    private static SceneFeature BuildingAt(long id, double longitude, double latitude)
    {
        const double side = 0.0002;
        return new SceneFeature
        {
            Id = id,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices =
                [
                    new(longitude, latitude, 0),
                    new(longitude + side, latitude, 0),
                    new(longitude + side, latitude + side, 0),
                    new(longitude, latitude + side, 0),
                    new(longitude, latitude, 0)
                ]
            },
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["objectid"] = id, ["name"] = "building", ["height"] = 10.0 }
        };
    }

    private static SceneFeature WithRoundFootprint(SceneFeature building, int corners)
    {
        const double radius = 0.0001;
        var center = building.Geometry.Vertices[0];
        return building with
        {
            Geometry = building.Geometry with
            {
                Vertices =
                [
                    .. Enumerable.Range(0, corners).Select(corner => new SceneVertex(
                        center.Longitude + (radius * Math.Cos(2 * Math.PI * corner / corners)),
                        center.Latitude + (radius * Math.Sin(2 * Math.PI * corner / corners)),
                        0))
                ]
            }
        };
    }

    private static async Task<List<List<long>>> ReadLeafTileFeatureIdsAsync(string assetRoot)
    {
        using var tileset = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Join(assetRoot, "tileset.json")));
        return [.. LeafContentUris(tileset.RootElement.GetProperty("root")).Select(uri => ReadFeatureIds(Path.Join(assetRoot, uri)))];
    }

    private static IEnumerable<string> LeafContentUris(JsonElement tile)
        => tile.TryGetProperty("children", out var children) && children.GetArrayLength() > 0
            ? children.EnumerateArray().SelectMany(LeafContentUris)
            : [tile.GetProperty("content").GetProperty("uri").GetString()!];

    private static List<long> ReadFeatureIds(string tilePath)
    {
        var glb = File.ReadAllBytes(tilePath);
        using var gltf = JsonDocument.Parse(ExtractJsonChunk(glb));
        var root = gltf.RootElement;
        var table = root.GetProperty("extensions").GetProperty("EXT_structural_metadata").GetProperty("propertyTables")[0];
        var view = root.GetProperty("bufferViews")[table.GetProperty("properties").GetProperty("objectid").GetProperty("values").GetInt32()];
        var binaryStart = 12 + 8 + BitConverter.ToInt32(glb, 12) + 8;
        var offset = binaryStart + (view.TryGetProperty("byteOffset", out var byteOffset) ? byteOffset.GetInt32() : 0);
        return [.. Enumerable.Range(0, table.GetProperty("count").GetInt32())
            .Select(row => (long)BitConverter.ToInt32(glb, offset + (row * sizeof(int))))];
    }
}
