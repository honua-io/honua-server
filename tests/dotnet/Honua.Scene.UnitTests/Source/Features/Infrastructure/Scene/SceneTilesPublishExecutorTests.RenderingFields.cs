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

public sealed partial class SceneTilesPublishExecutorTests
{
    [UnitTest]
    public async Task Execute_IncludeAttributesWithoutTheHeightField_ExtrudesLikeTheFullLayer()
    {
        SetResourceExtrusion(new MetadataV2ExtrusionInfo
        {
            HeightField = "height",
            BaseHeightField = "base",
            Unit = MetadataV2VerticalUnits.Meters
        });
        _featureSource.Features = SamplePolygons();

        var full = await _executor.RunDirectAsync(BuildIntent(sceneId: "all-fields"), CancellationToken.None);
        var named = await _executor.RunDirectAsync(BuildIntentIncluding("name"), CancellationToken.None);

        (await ReadRootRegionHeightsAsync(named.Result.AssetRoot))
            .Should().Be(await ReadRootRegionHeightsAsync(full.Result.AssetRoot));
        (await ReadMetadataPropertyNamesAsync(named.Result.AssetRoot)).Should().Equal("name");
    }

    [UnitTest]
    public async Task Execute_IncludeAttributesWithoutTheSymbologyField_BakesColorsAndOmitsTheStyleSidecar()
    {
        SetResourceSymbology(HeightSymbology());
        _featureSource.Features = SamplePolygons();

        var full = await _executor.RunDirectAsync(BuildIntent(sceneId: "all-fields"), CancellationToken.None);
        var named = await _executor.RunDirectAsync(BuildIntentIncluding("name"), CancellationToken.None);

        (await ReadVertexColorsAsync(named.Result.AssetRoot))
            .Should().Equal(await ReadVertexColorsAsync(full.Result.AssetRoot));
        File.Exists(Path.Join(named.Result.AssetRoot, "style.json")).Should().BeFalse();
        named.Result.Warnings.Should().ContainSingle(warning => warning.Contains("(height)", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_RenderingUsesAHiddenField_IsRefusedBeforeReadingFeatures(bool extruded)
    {
        _metadataProvider.SetGraph(BuildSceneGraph(
            extrusion: extruded ? new MetadataV2ExtrusionInfo { HeightField = "height" } : null,
            symbology: extruded ? null : HeightSymbology(),
            fields:
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "height", Type = MetadataV2FieldType.Integer, Hidden = true }
            ]));
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid).And.Contain("'height'");
        _featureSource.StreamInvocationCount.Should().Be(0);
    }

    private static Symbology3D HeightSymbology() => new()
    {
        DefaultColor = new Symbology3DColor(255, 255, 255),
        Rules =
        [
            new Symbology3DRule
            {
                Attribute = "height",
                Comparison = Symbology3DComparison.GreaterThan,
                Value = "30",
                Color = new Symbology3DColor(255, 0, 0)
            }
        ]
    };

    private static PublishIntent BuildIntentIncluding(string attribute)
        => BuildIntent() with
        {
            TargetConfig = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SceneTilesPublishExecutor.TargetConfigIncludeAttributes] = attribute
            }
        };

    private static async Task<List<string>> ReadMetadataPropertyNamesAsync(string assetRoot)
    {
        using var gltf = JsonDocument.Parse(ExtractJsonChunk(await ReadFirstTileAsync(assetRoot)));
        return gltf.RootElement
            .GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("schema").GetProperty("classes")
            .GetProperty("honua_feature_class").GetProperty("properties")
            .EnumerateObject().Select(static property => property.Name).ToList();
    }

    private static async Task<byte[]> ReadVertexColorsAsync(string assetRoot)
    {
        var glb = await ReadFirstTileAsync(assetRoot);
        using var gltf = JsonDocument.Parse(ExtractJsonChunk(glb));
        var root = gltf.RootElement;
        var accessor = root.GetProperty("meshes")[0].GetProperty("primitives")[0]
            .GetProperty("attributes").GetProperty("COLOR_0").GetInt32();
        var view = root.GetProperty("bufferViews")[root.GetProperty("accessors")[accessor].GetProperty("bufferView").GetInt32()];
        var binaryStart = 12 + 8 + BitConverter.ToInt32(glb, 12) + 8;
        var offset = view.TryGetProperty("byteOffset", out var byteOffset) ? byteOffset.GetInt32() : 0;
        return glb.AsSpan(binaryStart + offset, view.GetProperty("byteLength").GetInt32()).ToArray();
    }

    private static Task<byte[]> ReadFirstTileAsync(string assetRoot)
        => File.ReadAllBytesAsync(Path.Join(assetRoot, "tile_0000.glb"));
}
