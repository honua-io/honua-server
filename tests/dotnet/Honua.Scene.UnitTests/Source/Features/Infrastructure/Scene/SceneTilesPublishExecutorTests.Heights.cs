// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Publishing.Domain;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

// Vertex heights reach the tileset in metres, footprint Z bases extrusion, and polygon holes are reported.
public sealed partial class SceneTilesPublishExecutorTests
{
    [UnitTest]
    public async Task Execute_PolygonWithInteriorRing_WarnsThatHolesRenderFilled()
    {
        BuildLayer();
        var polygons = SamplePolygons();
        polygons[0] = polygons[0] with { Geometry = polygons[0].Geometry with { InteriorRingCount = 1 } };
        _featureSource.Features = polygons;

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "courtyard"), CancellationToken.None);

        outcome.Result.Warnings.Should().Contain(
            "1 polygon feature(s) have interior rings (holes); holes are not cut, so those footprints render filled.");
    }

    [UnitTest]
    public async Task Execute_PolygonsWithoutInteriorRings_DoNotWarnAboutHoles()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "no-courtyard"), CancellationToken.None);

        outcome.Result.Warnings.Should().NotContain(warning => warning.Contains("interior rings", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task Execute_VerticalUnitFeet_ConvertsLineStringZToMeters()
    {
        BuildLayer();
        _featureSource.Features = LineStringsAtHeight(100.0);

        var outcome = await _executor.RunDirectAsync(BuildIntentWithVerticalUnit("feet"), CancellationToken.None);

        var (minHeight, maxHeight) = await ReadRootRegionHeightsAsync(outcome.Result.AssetRoot);
        minHeight.Should().BeApproximately(30.48, 1e-6);
        maxHeight.Should().BeApproximately(30.48, 1e-6);
    }

    [UnitTest]
    public async Task Execute_NoVerticalUnit_KeepsLineStringZAsMeters()
    {
        BuildLayer();
        _featureSource.Features = LineStringsAtHeight(100.0);

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var (minHeight, maxHeight) = await ReadRootRegionHeightsAsync(outcome.Result.AssetRoot);
        minHeight.Should().BeApproximately(100.0, 1e-6);
        maxHeight.Should().BeApproximately(100.0, 1e-6);
    }

    [UnitTest]
    public async Task Execute_UnknownVerticalUnit_ReturnsOptionsInvalid()
    {
        BuildLayer();
        _featureSource.Features = LineStringsAtHeight(100.0);

        var act = () => _executor.RunDirectAsync(BuildIntentWithVerticalUnit("furlongs"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        ex.And.Message.Should().Contain("verticalUnit");
    }

    [UnitTest]
    public async Task Execute_PolygonZWithoutBaseHeightField_ExtrudesFromFootprintMinZ()
    {
        BuildLayer();
        SetResourceExtrusion(new MetadataV2ExtrusionInfo
        {
            HeightField = "height",
            Unit = MetadataV2VerticalUnits.Meters
        });
        _featureSource.Features = [SquareFootprintAtHeight(250.0, extrusionHeight: 10)];

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "footprint-z"), CancellationToken.None);

        var (minHeight, maxHeight) = await ReadRootRegionHeightsAsync(outcome.Result.AssetRoot);
        minHeight.Should().BeApproximately(250.0, 1e-6);
        maxHeight.Should().BeApproximately(260.0, 1e-6);
    }

    private static PublishIntent BuildIntentWithVerticalUnit(string verticalUnit)
        => BuildIntent() with
        {
            TargetConfig = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SceneTilesPublishExecutor.TargetConfigVerticalUnit] = verticalUnit
            }
        };

    private static async Task<(double Min, double Max)> ReadRootRegionHeightsAsync(string assetRoot)
    {
        var tilesetJson = await File.ReadAllBytesAsync(Path.Join(assetRoot, "tileset.json"));
        using var tilesetDoc = JsonDocument.Parse(tilesetJson);
        var region = tilesetDoc.RootElement.GetProperty("root").GetProperty("boundingVolume").GetProperty("region");
        return (region[4].GetDouble(), region[5].GetDouble());
    }

    private static List<SceneFeature> LineStringsAtHeight(double height)
        =>
        [
            new()
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.LineString,
                    Vertices = [new SceneVertex(-122.5, 37.7, height), new SceneVertex(-122.4, 37.8, height)]
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "main" }
            }
        ];

    private static SceneFeature SquareFootprintAtHeight(double footprintHeight, int extrusionHeight)
        => new()
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices =
                [
                    new SceneVertex(-122.5, 37.7, footprintHeight),
                    new SceneVertex(-122.4, 37.7, footprintHeight),
                    new SceneVertex(-122.4, 37.8, footprintHeight),
                    new SceneVertex(-122.5, 37.8, footprintHeight),
                    new SceneVertex(-122.5, 37.7, footprintHeight)
                ]
            },
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = "tower",
                ["height"] = extrusionHeight
            }
        };
}
