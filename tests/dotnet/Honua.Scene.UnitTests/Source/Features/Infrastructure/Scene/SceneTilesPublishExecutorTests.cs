// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Publishing.Domain;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneTilesPublishExecutorTests : IDisposable
{
    private const int LayerId = 7;
    private readonly string _outputRoot;
    private readonly StubFeatureSource _featureSource;
    private readonly StubRegistrationService _registration;
    private readonly TestMetadataV2GraphProvider _metadataProvider;
    private readonly SceneTilesPublishExecutor _executor;

    public SceneTilesPublishExecutorTests()
    {
        _outputRoot = Path.Join(Path.GetTempPath(), $"honua-scene-{Guid.NewGuid():N}");
        _featureSource = new StubFeatureSource();
        _registration = new StubRegistrationService();
        _metadataProvider = new TestMetadataV2GraphProvider(BuildSceneGraph());

        var options = Options.Create(new SceneGenerationServerOptions
        {
            OutputRoot = _outputRoot,
            MaxFeatureCount = 50_000,
            GeneratorTag = "honua-test-generator/1.0"
        });
        var environment = new TestHostEnvironment();

        _executor = new SceneTilesPublishExecutor(
            _featureSource,
            _metadataProvider,
            environment,
            options,
            NullLogger<SceneTilesPublishExecutor>.Instance,
            _registration);
    }

    public void Dispose()
    {
        if (Directory.Exists(_outputRoot))
        {
            Directory.Delete(_outputRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task Execute_OutputRootIsFile_ThrowsSafeOutputErrorBeforeRegistration()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();
        await File.WriteAllTextAsync(_outputRoot, "blocks-directory-creation");
        try
        {
            var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);
            var failure = await act.Should().ThrowAsync<SceneOutputUnwritableException>();
            failure.Which.InnerException.Should().BeAssignableTo<IOException>();
            failure.Which.Message.Should().NotContain(_outputRoot);
            _registration.Records.Should().BeEmpty();
        }
        finally
        {
            File.Delete(_outputRoot);
        }
    }

    [UnitTest]
    public async Task Execute_SourceIoFailure_RemainsServiceUnavailable()
    {
        BuildLayer();
        _featureSource.StreamFailure = new IOException("source connection failed");

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var failure = await act.Should().ThrowAsync<ServiceUnavailableException>();
        failure.Which.InnerException.Should().BeSameAs(_featureSource.StreamFailure);
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Execute_ProducesDeterministicByteIdenticalOutput()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var intent1 = BuildIntent(sceneId: "deterministic-a");
        var intent2 = BuildIntent(sceneId: "deterministic-b");

        var outcome1 = await _executor.RunDirectAsync(intent1, CancellationToken.None);
        var outcome2 = await _executor.RunDirectAsync(intent2, CancellationToken.None);

        var tile1 = await File.ReadAllBytesAsync(Path.Join(outcome1.Result.AssetRoot, "tile_0000.glb"));
        var tile2 = await File.ReadAllBytesAsync(Path.Join(outcome2.Result.AssetRoot, "tile_0000.glb"));
        tile1.Should().Equal(tile2);

        var json1 = await File.ReadAllBytesAsync(Path.Join(outcome1.Result.AssetRoot, "tileset.json"));
        var json2 = await File.ReadAllBytesAsync(Path.Join(outcome2.Result.AssetRoot, "tileset.json"));
        json1.Should().Equal(json2);
    }

    [UnitTest]
    public async Task Execute_LargeFixtureAboveLodThreshold_ProducesMultiTileLodTileset()
    {
        // A feature set at/above the LOD threshold must
        // generate a multi-tile, multi-LOD tileset (REPLACE refinement, a
        // nested tile tree, more than one GLB) instead of one oversized tile.
        BuildLayer();
        _featureSource.Features = PointGrid(260, 260); // 67 600 features.

        var executor = BuildExecutor(new SceneGenerationServerOptions
        {
            OutputRoot = _outputRoot,
            MaxFeatureCount = 1_000_000,
            LodFeatureThreshold = 50_000,
            MaxFeaturesPerTile = 2_000,
            MaxLodDepth = 12,
            InteriorSampleCount = 128,
            GeneratorTag = "honua-test-generator/1.0"
        });

        var outcome = await executor.RunDirectAsync(BuildIntent(sceneId: "large-lod"), CancellationToken.None);

        outcome.Result.Summary.TileCount.Should().BeGreaterThan(1,
            "a >50k dataset must partition into multiple tiles.");

        var root = outcome.Result.AssetRoot;
        var glbCount = Directory.GetFiles(root, "tile_*.glb").Length;
        glbCount.Should().Be(outcome.Result.Summary.TileCount);
        glbCount.Should().BeGreaterThan(1);

        var tilesetBytes = await File.ReadAllBytesAsync(Path.Join(root, "tileset.json"));
        using var doc = JsonDocument.Parse(tilesetBytes);
        var rootTile = doc.RootElement.GetProperty("root");
        rootTile.GetProperty("refine").GetString().Should().Be("REPLACE");
        rootTile.GetProperty("children").GetArrayLength().Should().BeGreaterThan(0);

        // Geometric error refines: each child error is strictly less than root.
        var rootError = rootTile.GetProperty("geometricError").GetDouble();
        rootError.Should().BeGreaterThan(0.0);
        foreach (var child in rootTile.GetProperty("children").EnumerateArray())
        {
            child.GetProperty("geometricError").GetDouble().Should().BeLessThan(rootError);
        }
    }

    [UnitTest]
    public async Task Execute_LodOutput_IsDeterministicAcrossRuns()
    {
        BuildLayer();
        _featureSource.Features = PointGrid(80, 80); // 6 400 features.

        var serverOptions = new SceneGenerationServerOptions
        {
            OutputRoot = _outputRoot,
            MaxFeatureCount = 1_000_000,
            LodFeatureThreshold = 1_000, // force the LOD path for a small fixture.
            MaxFeaturesPerTile = 500,
            MaxLodDepth = 10,
            InteriorSampleCount = 64,
            GeneratorTag = "honua-test-generator/1.0"
        };
        var executorA = BuildExecutor(serverOptions);
        var executorB = BuildExecutor(serverOptions);

        var a = await executorA.RunDirectAsync(BuildIntent(sceneId: "lod-determ-a"), CancellationToken.None);
        var b = await executorB.RunDirectAsync(BuildIntent(sceneId: "lod-determ-b"), CancellationToken.None);

        a.Result.Summary.TileCount.Should().Be(b.Result.Summary.TileCount).And.BeGreaterThan(1);

        var tilesetA = await File.ReadAllBytesAsync(Path.Join(a.Result.AssetRoot, "tileset.json"));
        var tilesetB = await File.ReadAllBytesAsync(Path.Join(b.Result.AssetRoot, "tileset.json"));
        tilesetA.Should().Equal(tilesetB);

        for (var i = 0; i < a.Result.Summary.TileCount; i++)
        {
            var name = $"tile_{i:0000}.glb";
            var glbA = await File.ReadAllBytesAsync(Path.Join(a.Result.AssetRoot, name));
            var glbB = await File.ReadAllBytesAsync(Path.Join(b.Result.AssetRoot, name));
            glbA.Should().Equal(glbB, "LOD tile {0} must be byte-identical across runs.", name);
        }
    }

    [UnitTest]
    public async Task Execute_PreservesAttributesInGlbStructuralMetadata()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);
        var tile = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tile_0000.glb"));
        var json = ExtractJsonChunk(tile);

        using var doc = JsonDocument.Parse(json);
        var properties = doc.RootElement
            .GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("schema").GetProperty("classes")
            .GetProperty("honua_feature_class").GetProperty("properties");

        properties.TryGetProperty("name", out _).Should().BeTrue();
        properties.TryGetProperty("height", out _).Should().BeTrue();
    }

    [UnitTest]
    public async Task Execute_WithSymbology_EmitsStyleSidecarAndAdvertisesItInTileset()
    {
        var symbology = new Symbology3D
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
        BuildLayer();
        SetResourceSymbology(symbology);
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        // style.json sidecar is emitted with the contract shape.
        var stylePath = Path.Join(outcome.Result.AssetRoot, "style.json");
        File.Exists(stylePath).Should().BeTrue("a layer with symbology must emit the style-metadata contract.");
        using (var styleJson = JsonDocument.Parse(await File.ReadAllBytesAsync(stylePath)))
        {
            styleJson.RootElement.GetProperty("encoding").GetString().Should().Be("3d-tiles-styling");
            var conditions = styleJson.RootElement.GetProperty("style").GetProperty("color").GetProperty("conditions");
            conditions[0][0].GetString().Should().Be("${height} > 30");
            conditions[0][1].GetString().Should().Be("color('#ff0000', 1)");
        }

        // tileset.json advertises the style contract via extras.
        var tilesetBytes = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tileset.json"));
        using (var tilesetJson = JsonDocument.Parse(tilesetBytes))
        {
            var style = tilesetJson.RootElement.GetProperty("extras").GetProperty("honua_style");
            style.GetProperty("encoding").GetString().Should().Be("3d-tiles-styling");
            style.GetProperty("uri").GetString().Should().Be("style.json");
        }

        // GLB bakes a COLOR_0 attribute; feature B (height 50 > 30) resolves to red.
        var tile = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tile_0000.glb"));
        var glbJson = ExtractJsonChunk(tile);
        using var doc = JsonDocument.Parse(glbJson);
        doc.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0]
            .GetProperty("attributes").TryGetProperty("COLOR_0", out _).Should().BeTrue(
            "a symbology-driven tileset must bake per-feature vertex colors.");
        doc.RootElement.GetProperty("materials")[0].GetProperty("alphaMode").GetString().Should().Be("BLEND");
    }

    [UnitTest]
    public async Task Execute_NoSymbology_OmitsStyleSidecarAndExtras()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        File.Exists(Path.Join(outcome.Result.AssetRoot, "style.json")).Should().BeFalse(
            "a layer with no symbology must not emit a style sidecar.");

        var tilesetBytes = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tileset.json"));
        using var tilesetJson = JsonDocument.Parse(tilesetBytes);
        tilesetJson.RootElement.TryGetProperty("extras", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task Execute_RegistersSceneWithBoundsCoveringAllFeatures()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        _registration.Records.Should().ContainSingle();
        var record = _registration.Records[0];
        record.Extent.Should().NotBeNull();
        record.Extent!.XMin.Should().BeLessThanOrEqualTo(-122.5);
        record.Extent.YMin.Should().BeLessThanOrEqualTo(37.7);
        record.Extent.XMax.Should().BeGreaterThanOrEqualTo(-122.4);
        record.Extent.YMax.Should().BeGreaterThanOrEqualTo(37.8);
        outcome.Result.Summary.BoundingRegionDegrees.Should().HaveCount(4);
    }

    [UnitTest]
    public async Task Execute_WithObjectStore_ReplicatesTreeAndRecordsStoragePrefix()
    {
        // Statelessness (ADR-0060): when an object store is available
        // the publish path must upload the promoted tileset tree under a stable
        // scenes/{sceneId} prefix and record that prefix on the registration so
        // any node can hydrate and serve it. The promoted local dir is stamped
        // with a hydration marker so the publishing node treats it as a cache.
        BuildLayer();
        _featureSource.Features = SamplePolygons();
        var storage = new InMemoryCloudFileStorage();
        var executor = BuildExecutor(storage);

        var outcome = await executor.RunDirectAsync(
            BuildIntent(sceneId: "replicated"), CancellationToken.None);

        var record = _registration.Records.Single(r => r.Id == "replicated");
        record.AssetStoragePrefix.Should().Be("scenes/replicated",
            "the registration must record the object-store prefix so other nodes can hydrate.");

        storage.Keys.Should().Contain("scenes/replicated/tileset.json");
        storage.Keys.Should().Contain("scenes/replicated/tile_0000.glb");
        storage.Keys.Should().Contain($"scenes/replicated/{SceneAssetHydration.ManifestObjectName}");

        File.Exists(Path.Join(outcome.Result.AssetRoot, SceneAssetHydration.MarkerFileName))
            .Should().BeTrue("the promoted local dir must be stamped so the publishing node treats it as a cache.");
        // The marker is a local-only stamp; it must NOT be replicated to the store.
        storage.Keys.Should().NotContain($"scenes/replicated/{SceneAssetHydration.MarkerFileName}");
    }

    [UnitTest]
    public async Task Execute_WithoutObjectStore_RecordsNullStoragePrefix()
    {
        // With no object store configured the scene stays node-local and the
        // registration carries no storage prefix, so serving hydration is skipped
        // entirely.
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "node-local"), CancellationToken.None);

        var record = _registration.Records.Single(r => r.Id == "node-local");
        record.AssetStoragePrefix.Should().BeNull(
            "with no object store the scene must remain filesystem-only.");
        File.Exists(Path.Join(outcome.Result.AssetRoot, SceneAssetHydration.MarkerFileName))
            .Should().BeFalse("no hydration marker is written when there is nothing to hydrate from.");
    }

    [UnitTest]
    public async Task Execute_UnknownLayer_ReturnsLayerNotFoundCode()
    {
        _metadataProvider.SetGraph(new MetadataV2Graph
        {
            Revision = 2,
            Environment = "test",
            GeneratedAt = DateTimeOffset.UtcNow
        });
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.LayerNotFound);
    }

    [UnitTest]
    public async Task Execute_LayerWithoutCrs_ReturnsCrsUnknownCode()
    {
        BuildLayer(spatialReference: new SpatialReference { Wkid = 0 });
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.LayerCrsUnknown);
    }

    [UnitTest]
    public async Task Execute_ExceedingFeatureLimit_ReturnsFeatureLimitCode()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var intent = BuildIntent();
        var configWithLimit = new Dictionary<string, string>(intent.TargetConfig, StringComparer.Ordinal)
        {
            [SceneTilesPublishExecutor.TargetConfigMaxFeatureCount] = "1"
        };
        var limited = intent with { TargetConfig = configWithLimit };

        var act = () => _executor.RunDirectAsync(limited, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.FeatureLimitExceeded);
    }

    [UnitTest]
    public async Task Execute_FeaturesWithMixedGeometryKinds_ReturnsUnsupportedGeometryType()
    {
        // GeometryTileBuilder.BuildGlb requires every feature in a tile to
        // share a single SceneGeometryKind. Without the executor's mixed-kind
        // pre-check the build phase throws ArgumentException, which the
        // catch-all wrapped in ServiceUnavailableException → 503. The
        // documented contract is SCENE_UNSUPPORTED_GEOMETRY_TYPE → 400.
        BuildLayer();
        _featureSource.Features = MixedKindFeatures();

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "mixed-kinds"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.UnsupportedGeometryType);
        ex.And.Message.Should().Contain("mixes geometry kinds");
    }

    [UnitTest]
    public async Task Execute_AllPolygonsDegenerate_ReturnsOptionsInvalid()
    {
        // Every polygon collapses to <3 distinct ring vertices, so
        // GeometryTileBuilder would emit zero triangles and throw
        // InvalidOperationException("No vertices produced for tile.").
        // The executor's degeneracy pre-check must surface this as
        // SCENE_OPTIONS_INVALID / 400 instead of letting it 503.
        BuildLayer();
        _featureSource.Features = DegeneratePolygons();

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "degenerate-polygons"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        ex.And.Message.Should().Contain("degenerate");
    }

    [UnitTest]
    public async Task Execute_AllLineStringsDegenerate_ReturnsOptionsInvalid()
    {
        // Sibling case: lines need at least 2 vertices to emit an edge.
        // Single-vertex line features collapse to no output and would
        // 503 at build time without the pre-check.
        BuildLayer();
        _featureSource.Features = DegenerateLineStrings();

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "degenerate-lines"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        ex.And.Message.Should().Contain("degenerate");
    }

    [UnitTest]
    public async Task Execute_LodPathDegenerateLeaf_DropsLeafAndEmitsValidTiles()
    {
        // The layer-level LOD guard proves only that the whole layer has a valid
        // feature. Drop a quadtree leaf containing only degenerate features and
        // still emit the valid tiles.
        BuildLayer();
        _featureSource.Features = ValidLinesWithDegenerateCluster();

        var executor = BuildExecutor(new SceneGenerationServerOptions
        {
            OutputRoot = _outputRoot,
            MaxFeatureCount = 1_000_000,
            LodFeatureThreshold = 50, // force the LOD path for this small fixture.
            MaxFeaturesPerTile = 20,
            MaxLodDepth = 12,
            InteriorSampleCount = 64,
            GeneratorTag = "honua-test-generator/1.0"
        });

        // Must NOT throw: the degenerate-only leaf is dropped, not aborted.
        var outcome = await executor.RunDirectAsync(
            BuildIntent(sceneId: "lod-degenerate-leaf"), CancellationToken.None);

        outcome.Result.Summary.TileCount.Should().BeGreaterThan(0,
            "the valid lines elsewhere must still produce at least one tile.");

        var root = outcome.Result.AssetRoot;
        var glbCount = Directory.GetFiles(root, "tile_*.glb").Length;
        glbCount.Should().Be(outcome.Result.Summary.TileCount).And.BeGreaterThan(0);

        // Every emitted GLB must be a real, non-empty tile.
        foreach (var glb in Directory.GetFiles(root, "tile_*.glb"))
        {
            new FileInfo(glb).Length.Should().BeGreaterThan(0);
        }
    }

    [UnitTest]
    public async Task Execute_AppliesExtrusionOverrideToProduceVerticalGeometry()
    {
        BuildLayer();
        SetResourceExtrusion(new MetadataV2ExtrusionInfo
        {
            HeightField = "height",
            Unit = MetadataV2VerticalUnits.Meters
        });
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);
        var tile = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tile_0000.glb"));
        var json = ExtractJsonChunk(tile);

        using var doc = JsonDocument.Parse(json);
        var positionAccessor = doc.RootElement.GetProperty("accessors")[0];
        var maxZ = positionAccessor.GetProperty("max")[2].GetDouble();
        var minZ = positionAccessor.GetProperty("min")[2].GetDouble();
        // Extrusion produces a Z spread; in ECEF this manifests as a meaningful
        // delta on the up axis, larger than the floating-point noise of a
        // flat tile.
        (maxZ - minZ).Should().BeGreaterThan(1.0);

        // Bounds in summary should reflect the extruded max height.
        outcome.Result.Summary.BoundingRegionDegrees.Should().HaveCount(4);
    }

    [UnitTest]
    public async Task Execute_RejectsCollidingSceneIdAsValidation()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();
        _registration.RejectNextRegistration = true;

        var act = () => _executor.RunDirectAsync(BuildIntent(sceneId: "duplicate"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.SceneRegistrationConflict);
        ex.And.Message.Should().Contain("id 'duplicate' or name");
    }

    [UnitTest]
    public async Task Execute_RejectsSceneIdWithPathTraversal()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(sceneId: "../etc/escape"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        Directory.Exists(_outputRoot).Should().BeFalse(
            "validation must reject before any directory is created.");
    }

    [UnitTest]
    public async Task Execute_BoundingRegionMaxHeight_AccountsForBaseHeightField()
    {
        BuildLayer();
        SetResourceExtrusion(new MetadataV2ExtrusionInfo
        {
            HeightField = "height",
            BaseHeightField = "base",
            Unit = MetadataV2VerticalUnits.Meters
        });
        _featureSource.Features = SamplePolygons(baseHeight: 100.0);

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        var tile = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tile_0000.glb"));
        var json = ExtractJsonChunk(tile);
        using var doc = JsonDocument.Parse(json);
        // GLB Z bounds reflect baseHeight + extrusionHeight in ECEF space.
        var positionAccessor = doc.RootElement.GetProperty("accessors")[0];
        var maxZ = positionAccessor.GetProperty("max")[2].GetDouble();
        var minZ = positionAccessor.GetProperty("min")[2].GetDouble();
        (maxZ - minZ).Should().BeGreaterThan(50.0,
            "the prism spans baseHeight=100 to baseHeight+max(height)=150");

        // The on-disk tileset bounding region must include the 100m base offset
        // in addition to the extrusion height (at most roughly 50m).
        var tilesetJson = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tileset.json"));
        using var tilesetDoc = JsonDocument.Parse(tilesetJson);
        var region = tilesetDoc.RootElement.GetProperty("root").GetProperty("boundingVolume").GetProperty("region");
        var minHeightMeters = region[4].GetDouble();
        var maxHeightMeters = region[5].GetDouble();
        minHeightMeters.Should().BeApproximately(100.0, 0.001);
        maxHeightMeters.Should().BeApproximately(150.0, 0.001);
    }

    [UnitTest]
    public async Task Execute_BoundingRegion_HandlesDownwardExtrusion()
    {
        // AEC and infrastructure workflows extrude downward (basements,
        // underground utilities) by passing a negative height value. The
        // GLB writer puts the "top" face below the "base" in that case;
        // the bounding region must still enclose the prism. Without the
        // signed-min/max fix, region.maxHeight would be capped at the
        // negative topZ (~-25m) instead of the actual surface baseHeight (0m),
        // causing CesiumJS to cull the tile prematurely above ground level.
        BuildLayer();
        SetResourceExtrusion(new MetadataV2ExtrusionInfo
        {
            HeightField = "height",
            Unit = MetadataV2VerticalUnits.Meters
        });
        _featureSource.Features = DownwardExtrusionPolygons();

        var outcome = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "downward-extrusion"), CancellationToken.None);

        var tilesetJson = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tileset.json"));
        using var tilesetDoc = JsonDocument.Parse(tilesetJson);
        var region = tilesetDoc.RootElement.GetProperty("root").GetProperty("boundingVolume").GetProperty("region");
        var minHeightMeters = region[4].GetDouble();
        var maxHeightMeters = region[5].GetDouble();
        // Downward-extruded prism with baseHeight=0 and heights {-25, -50}
        // spans Z ∈ [-50, 0]. The bounding region must enclose both faces.
        minHeightMeters.Should().BeApproximately(-50.0, 0.001,
            "downward-extruded prism reaches baseHeight + min(negativeHeight) = -50m.");
        maxHeightMeters.Should().BeApproximately(0.0, 0.001,
            "the surface (baseHeight=0) is the prism's upper bound for downward extrusion.");
    }

    [UnitTest]
    public async Task Execute_DuplicateSceneIdPreservesExistingFiles()
    {
        // Pre-populate the registry with an existing record so the preflight
        // detects the conflict before any filesystem writes happen.
        _registration.Records.Add(new SceneDatasetRecord
        {
            DatasetId = Guid.NewGuid(),
            Id = "existing-scene",
            Name = "Existing scene",
            AssetRoot = "/tmp/existing",
            TilesetFileName = "tileset.json",
            DatasetType = SceneDatasetType.HostedTiles,
            CachePolicy = SceneCachePolicy.Default,
            IsPublic = true,
            Status = SceneDatasetStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = "test"
        });

        // Pre-create the on-disk artifacts to verify the executor does not
        // overwrite them when the sceneId already exists in the registry.
        var existingDir = Path.Join(_outputRoot, "existing-scene");
        Directory.CreateDirectory(existingDir);
        var existingTileBytes = new byte[] { 0x01, 0x02, 0x03 };
        var existingTilesetBytes = Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"1.1\"}}");
        await File.WriteAllBytesAsync(Path.Join(existingDir, "tile_0000.glb"), existingTileBytes);
        await File.WriteAllBytesAsync(Path.Join(existingDir, "tileset.json"), existingTilesetBytes);

        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(sceneId: "existing-scene"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.SceneRegistrationConflict);

        // Files must remain byte-identical — preflight catches the duplicate
        // before Directory.CreateDirectory or File.WriteAllBytesAsync runs.
        (await File.ReadAllBytesAsync(Path.Join(existingDir, "tile_0000.glb")))
            .Should().Equal(existingTileBytes);
        (await File.ReadAllBytesAsync(Path.Join(existingDir, "tileset.json")))
            .Should().Equal(existingTilesetBytes);
    }

    [UnitTest]
    public async Task Execute_RejectsExplicitSceneIdLongerThanLimit()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var tooLong = new string('a', 65);
        var act = () => _executor.RunDirectAsync(BuildIntent(sceneId: tooLong), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        Directory.Exists(Path.Join(_outputRoot, tooLong)).Should().BeFalse(
            "validation must reject before any directory is created.");
    }

    [UnitTest]
    public async Task Execute_RejectsExplicitSceneIdWithTrailingHyphen()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(sceneId: "scene-"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
    }

    [UnitTest]
    public async Task Execute_RejectsCacheMaxAgeAboveLimit()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "cache-too-long", cacheMaxAgeSeconds: 86_401),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        Directory.Exists(Path.Join(_outputRoot, "cache-too-long")).Should().BeFalse(
            "validation must reject before any directory is created.");
    }

    [UnitTest]
    public async Task Execute_RejectsInvalidEditionGate()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "bad-gate", editionGate: "Pro Edition!"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
    }

    [UnitTest]
    public async Task Execute_RejectsDisplayNameLongerThanLimit()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var longName = new string('a', 129);
        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "long-name", displayName: longName),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
    }

    [UnitTest]
    public async Task Execute_AutoGeneratedSceneIdHandlesNonAsciiLayerName()
    {
        var fields = new[]
        {
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Length = null, Nullable = false },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Length = null, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 64, Nullable = true },
            new MetadataV2Field { Name = "height", Type = MetadataV2FieldType.Integer, Length = null, Nullable = true }
        };
        _metadataProvider.SetGraph(BuildSceneGraph(resourceName: "Bâtiments-2026", fields: fields));
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        // The auto-generated id must satisfy the canonical SceneDatasetValidator
        // pattern even when the source layer name carries non-ASCII characters.
        outcome.Result.SceneId.Should().MatchRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$");
        outcome.Result.SceneId.Should().NotContainAny("â", "Â", "â");
    }

    [UnitTest]
    public async Task Execute_AcceptsCacheMaxAgeAtBoundary()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "cache-boundary", cacheMaxAgeSeconds: 86_400),
            CancellationToken.None);

        outcome.Result.SceneId.Should().Be("cache-boundary");
    }

    [UnitTest]
    public async Task Execute_RegistrationConflictAfterPreflight_PreservesExistingFinalFiles()
    {
        // Simulate the concurrent-publish race: two requests with the same
        // sceneId both pass the preflight (registry empty), the winner finishes
        // first and registers, and the loser's RegisterAsync throws
        // SceneDatasetAlreadyExistsException. The loser must NOT overwrite the
        // winner's final-path files. Pre-creating the final-path bytes here
        // models the post-winner state.
        var finalDir = Path.Join(_outputRoot, "concurrent-loser");
        Directory.CreateDirectory(finalDir);
        var winnerTileBytes = new byte[] { 0xAA, 0xBB, 0xCC };
        var winnerTilesetBytes = Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"1.1\"},\"winner\":true}");
        await File.WriteAllBytesAsync(Path.Join(finalDir, "tile_0000.glb"), winnerTileBytes);
        await File.WriteAllBytesAsync(Path.Join(finalDir, "tileset.json"), winnerTilesetBytes);

        // Preflight returns null (registry record is hidden) but RegisterAsync
        // throws — this is the case the staging-then-promote path is meant to
        // close.
        _registration.RejectNextRegistration = true;
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(BuildIntent(sceneId: "concurrent-loser"), CancellationToken.None);
        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.SceneRegistrationConflict);

        // Winner's bytes survived: registration failed before the rename, and
        // the loser's outputs were staged under a separate intent-scoped
        // directory.
        (await File.ReadAllBytesAsync(Path.Join(finalDir, "tile_0000.glb")))
            .Should().Equal(winnerTileBytes);
        (await File.ReadAllBytesAsync(Path.Join(finalDir, "tileset.json")))
            .Should().Equal(winnerTilesetBytes);

        // Staging directory must be cleaned up — only the final dir remains.
        var stagingEntries = Directory.GetDirectories(_outputRoot, ".staging-*");
        stagingEntries.Should().BeEmpty(
            "the executor must remove its staging directory when registration rejects the publish.");
    }

    [UnitTest]
    public async Task Execute_OverwritesStaleFinalDir_WhenRegistryHasNoRecord()
    {
        // A previous partial run can leave detritus at the final path even
        // though the registry has no record (e.g. crash between move and a
        // hypothetical post-promote step). The staging promotion path must
        // overwrite the stale directory so the registry record and disk
        // contents agree.
        var finalDir = Path.Join(_outputRoot, "stale-overwrite");
        Directory.CreateDirectory(finalDir);
        await File.WriteAllBytesAsync(Path.Join(finalDir, "leftover.txt"),
            Encoding.UTF8.GetBytes("orphaned"));

        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "stale-overwrite"), CancellationToken.None);

        outcome.Result.SceneId.Should().Be("stale-overwrite");
        File.Exists(Path.Join(finalDir, "leftover.txt")).Should().BeFalse(
            "stale detritus must be removed during staging promotion.");
        File.Exists(Path.Join(finalDir, "tile_0000.glb")).Should().BeTrue();
        File.Exists(Path.Join(finalDir, "tileset.json")).Should().BeTrue();
    }

    [UnitTest]
    public async Task Execute_SuccessfulGeneration_LeavesNoStagingDirectory()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var outcome = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "no-staging"), CancellationToken.None);

        outcome.Result.SceneId.Should().Be("no-staging");
        var stagingEntries = Directory.GetDirectories(_outputRoot, ".staging-*");
        stagingEntries.Should().BeEmpty(
            "successful generation promotes staging to the final scene path; no staging dir should linger.");
    }

    [UnitTest]
    public async Task Execute_NoZValuesAndNoExtrusion_EmitsFlatZeroWarning()
    {
        // A 2D layer without extrusionInfo must report the documented flat-at-Z=0
        // warning so operators can detect lost vertical fidelity. This requires
        // vertices without Height values.
        BuildLayer();
        _featureSource.Features = SamplePolygonsWithoutZ();

        var outcome = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "flat-warning"), CancellationToken.None);

        outcome.Result.Warnings.Should().Contain(
            "Layer has no Z values and no extrusion configured; output is flat at Z=0.",
            "the flat-Z=0 warning must fire when neither vertex Z nor extrusion is configured.");
    }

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

    [UnitTest]
    public async Task Execute_PromotionFailureAfterRegistration_DeactivatesRegistryRecord()
    {
        // Pre-create a regular file at the final path. Directory.Exists()
        // returns false (it's a file, not a directory), so the promotion
        // path skips the stale-dir delete and proceeds straight to
        // Directory.Move — which throws because the destination file
        // already occupies the slot. The executor must then compensate
        // by deactivating the registry record it inserted moments before.
        Directory.CreateDirectory(_outputRoot);
        var finalPath = Path.Join(_outputRoot, "promo-fail");
        await File.WriteAllTextAsync(finalPath, "blocks-move");

        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "promo-fail"), CancellationToken.None);
        await act.Should().ThrowAsync<SceneOutputUnwritableException>();

        // The registry insert preceded the failed promotion, but the
        // executor must call DeactivateAsync on the inserted record so
        // the serving path does not resolve a record whose AssetRoot
        // bytes were never written.
        _registration.Records.Should().ContainSingle(r => r.Id == "promo-fail");
        var record = _registration.Records.Single(r => r.Id == "promo-fail");
        _registration.DeactivatedDatasetIds.Should().Contain(record.DatasetId,
            "the executor must compensate the registration when staging promotion fails.");
        record.Status.Should().Be(SceneDatasetStatus.Inactive,
            "the compensated record must reflect the inactive status the serving path filters on.");

        // Staging directory is still cleaned up via the finally block.
        var stagingEntries = Directory.GetDirectories(_outputRoot, ".staging-*");
        stagingEntries.Should().BeEmpty(
            "the executor's finally block must remove the staging directory even when promotion fails.");
    }

    [UnitTest]
    public async Task Execute_DefaultDisplayName_IsUniquePerSceneId()
    {
        // Two generations of the same layer with different sceneIds must
        // produce different default display names so the registry's name
        // uniqueness constraint does not surface as an id-only conflict.
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var first = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "buildings-aaa"), CancellationToken.None);
        var second = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "buildings-bbb"), CancellationToken.None);

        first.Result.SceneId.Should().Be("buildings-aaa");
        second.Result.SceneId.Should().Be("buildings-bbb");
        _registration.Records.Should().HaveCount(2);
        var firstRecord = _registration.Records.Single(r => r.Id == "buildings-aaa");
        var secondRecord = _registration.Records.Single(r => r.Id == "buildings-bbb");
        firstRecord.Name.Should().Be("Buildings (buildings-aaa)");
        secondRecord.Name.Should().Be("Buildings (buildings-bbb)");
        firstRecord.Name.Should().NotBe(secondRecord.Name,
            "default display names must be unique so repeated generations of the same layer do not collide on the registry name uniqueness constraint.");
    }

    [UnitTest]
    public async Task Execute_ExplicitDisplayName_OverridesAutoSuffix()
    {
        // Explicit displayName is preserved as-is; the auto suffix only
        // applies when the operator omits the field.
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        await _executor.RunDirectAsync(
            BuildIntent(sceneId: "named-scene", displayName: "Custom Display"),
            CancellationToken.None);

        var record = _registration.Records.Single(r => r.Id == "named-scene");
        record.Name.Should().Be("Custom Display");
    }

    [UnitTest]
    public async Task Execute_ProtectedLayer_RegistersSceneAsProtectedWithRoles()
    {
        // Source layers with a non-anonymous
        // access policy must materialise non-public scenes that forward
        // the role allow-list. Without this mapping, generating a tileset
        // from a protected layer would publish its geometry/attributes
        // anonymously through /scenes/{sceneId}/... — an RBAC bypass.
        var allowedRoles = new[] { "fieldops", "engineering" };
        var protectedPolicy = new AccessPolicy
        {
            AllowAnonymous = false,
            AllowedRoles = allowedRoles
        };
        BuildLayer(accessPolicy: protectedPolicy);
        _featureSource.Features = SamplePolygons();

        await _executor.RunDirectAsync(
            BuildIntent(sceneId: "protected-scene"), CancellationToken.None);

        var record = _registration.Records.Single(r => r.Id == "protected-scene");
        record.IsPublic.Should().BeFalse(
            "scenes derived from protected layers must not be served anonymously.");
        record.RequiresAuth.Should().BeTrue();
        record.AllowedRoles.Should().NotBeNull().And.BeEquivalentTo(allowedRoles,
            "the layer's role allow-list must travel with the scene record.");
    }

    [UnitTest]
    public async Task Execute_AnonymousLayer_RegistersSceneAsPublic()
    {
        // AllowAnonymous=true on the source layer means anonymous reads
        // are accepted, so the scene tileset stays public.
        var anonymousPolicy = new AccessPolicy { AllowAnonymous = true };
        BuildLayer(accessPolicy: anonymousPolicy);
        _featureSource.Features = SamplePolygons();

        await _executor.RunDirectAsync(
            BuildIntent(sceneId: "anon-scene"), CancellationToken.None);

        var record = _registration.Records.Single(r => r.Id == "anon-scene");
        record.IsPublic.Should().BeTrue();
        record.RequiresAuth.Should().BeFalse();
        record.AllowedRoles.Should().BeNull();
    }

    [UnitTest]
    public async Task Execute_NoAccessPolicy_DefaultsToPublic()
    {
        // Layers with no AccessPolicy keep the historic public-scene
        // default; only an explicit AllowAnonymous=false flips the bit.
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        await _executor.RunDirectAsync(
            BuildIntent(sceneId: "default-scene"), CancellationToken.None);

        var record = _registration.Records.Single(r => r.Id == "default-scene");
        record.IsPublic.Should().BeTrue();
        record.RequiresAuth.Should().BeFalse();
    }

    [UnitTest]
    public async Task Execute_DuplicateSceneId_DoesNotEnumerateFeatureSource()
    {
        // Performance regression: validators and registry preflight must
        // run BEFORE feature streaming so a 409 does not drag a full
        // 50 000-feature page through PostGIS first. Pre-seed the registry
        // with the target sceneId, then verify the executor refuses
        // before the StubFeatureSource records a single Stream call.
        BuildLayer();
        _featureSource.Features = SamplePolygons();
        _registration.Records.Add(new SceneDatasetRecord
        {
            DatasetId = Guid.NewGuid(),
            Id = "preexisting-scene",
            Name = "Existing",
            AssetRoot = "/var/lib/honua/scenes/preexisting-scene",
            TilesetFileName = "tileset.json",
            DatasetType = SceneDatasetType.HostedTiles,
            CachePolicy = new SceneCachePolicy(3600, NoStore: false),
            IsPublic = true,
            RequiresAuth = false,
            Status = SceneDatasetStatus.Active,
            Revision = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = "test"
        });

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "preexisting-scene"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.SceneRegistrationConflict);
        _featureSource.StreamInvocationCount.Should().Be(0,
            "the registry preflight must reject duplicate sceneIds before enumerating the feature source.");
    }

    [UnitTest]
    public async Task Execute_InvalidExplicitSceneId_DoesNotEnumerateFeatureSource()
    {
        // Mirror of the duplicate-id case for invalid sceneId values:
        // an unparseable slug must be rejected before any DB streaming.
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var act = () => _executor.RunDirectAsync(
            BuildIntent(sceneId: "not valid id with spaces"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        _featureSource.StreamInvocationCount.Should().Be(0,
            "sceneId validation must run before any feature-source enumeration.");
    }

    [UnitTest]
    public async Task Execute_PropertyIdCollision_DeduplicatesDeterministically()
    {
        // SanitizePropertyId collapses non-alphanumerics to '_', so source
        // field names like "a-b" and "a_b" both map to "a_b" and would
        // shadow each other in EXT_structural_metadata.schema.classes.
        var fields = new[]
        {
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Length = null, Nullable = false },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Length = null, Nullable = false },
            new MetadataV2Field { Name = "a-b", Type = MetadataV2FieldType.String, Length = 64, Nullable = true },
            new MetadataV2Field { Name = "a_b", Type = MetadataV2FieldType.String, Length = 64, Nullable = true }
        };
        _metadataProvider.SetGraph(BuildSceneGraph(fields: fields));

        var basePolygons = SamplePolygons();
        var withCollidingFields = new List<SceneFeature>(basePolygons.Count);
        foreach (var poly in basePolygons)
        {
            var attrs = new Dictionary<string, object?>(poly.Attributes, StringComparer.Ordinal)
            {
                ["a-b"] = "hyphen-source",
                ["a_b"] = "underscore-source"
            };
            withCollidingFields.Add(poly with { Attributes = attrs });
        }
        _featureSource.Features = withCollidingFields;

        var outcome = await _executor.RunDirectAsync(
            BuildIntent(sceneId: "collision-test"), CancellationToken.None);

        var tile = await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "tile_0000.glb"));
        using var doc = JsonDocument.Parse(ExtractJsonChunk(tile));
        var properties = doc.RootElement
            .GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("schema").GetProperty("classes")
            .GetProperty("honua_feature_class").GetProperty("properties");

        properties.TryGetProperty("a_b", out _).Should().BeTrue(
            "the first sanitized id keeps the canonical name.");
        properties.TryGetProperty("a_b_2", out _).Should().BeTrue(
            "the second collision must receive a deterministic suffix so it is not lost.");
    }

    [UnitTest]
    public async Task Execute_NegativeCacheMaxAgeSeconds_ReturnsOptionsInvalid()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var intent = BuildIntent(sceneId: "negative-cache");
        var configWithNegative = new Dictionary<string, string>(intent.TargetConfig, StringComparer.Ordinal)
        {
            [SceneTilesPublishExecutor.TargetConfigCacheMaxAge] = "-1"
        };
        var bad = intent with { TargetConfig = configWithNegative };

        var act = () => _executor.RunDirectAsync(bad, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        ex.And.Message.Should().Contain("cacheMaxAgeSeconds");
    }

    [UnitTest]
    public async Task Execute_NonNumericCacheMaxAgeSeconds_ReturnsOptionsInvalid()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var intent = BuildIntent(sceneId: "nan-cache");
        var configWithNaN = new Dictionary<string, string>(intent.TargetConfig, StringComparer.Ordinal)
        {
            [SceneTilesPublishExecutor.TargetConfigCacheMaxAge] = "not-a-number"
        };
        var bad = intent with { TargetConfig = configWithNaN };

        var act = () => _executor.RunDirectAsync(bad, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
    }

    [UnitTest]
    public async Task Execute_NonPositiveMaxFeatureCount_ReturnsOptionsInvalid()
    {
        BuildLayer();
        _featureSource.Features = SamplePolygons();

        var intent = BuildIntent(sceneId: "zero-cap");
        var configWithZero = new Dictionary<string, string>(intent.TargetConfig, StringComparer.Ordinal)
        {
            [SceneTilesPublishExecutor.TargetConfigMaxFeatureCount] = "0"
        };
        var bad = intent with { TargetConfig = configWithZero };

        var act = () => _executor.RunDirectAsync(bad, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.And.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
    }

    [UnitTest]
    public async Task Execute_BigIntegerValues_PreservedWithoutClamping()
    {
        var fields = new[]
        {
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Length = null, Nullable = false },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Length = null, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 64, Nullable = true },
            new MetadataV2Field { Name = "height", Type = MetadataV2FieldType.Integer, Length = null, Nullable = true },
            new MetadataV2Field { Name = "big_id", Type = MetadataV2FieldType.BigInteger, Length = null, Nullable = true }
        };
        _metadataProvider.SetGraph(BuildSceneGraph(fields: fields));

        var basePolygons = SamplePolygons();
        var bigValues = new long[] { (long)int.MaxValue + 100L, (long)int.MinValue - 100L };
        var withBigId = new List<SceneFeature>(basePolygons.Count);
        for (var i = 0; i < basePolygons.Count; i++)
        {
            var attrs = new Dictionary<string, object?>(basePolygons[i].Attributes, StringComparer.Ordinal)
            {
                ["big_id"] = bigValues[i]
            };
            withBigId.Add(basePolygons[i] with { Attributes = attrs });
        }
        _featureSource.Features = withBigId;

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);

        outcome.Result.Warnings.Should().NotContain(w =>
            w.Contains("big_id", StringComparison.Ordinal)
            && w.Contains("clamped", StringComparison.Ordinal));
    }

    private void BuildLayer(
        SpatialReference? spatialReference = null,
        AccessPolicy? accessPolicy = null)
    {
        var sr = spatialReference ?? SpatialReference.Create(4326, 4326);
        var fields = new[]
        {
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Length = null, Nullable = false },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Length = null, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 64, Nullable = true },
            new MetadataV2Field { Name = "height", Type = MetadataV2FieldType.Integer, Length = null, Nullable = true }
        };
        _metadataProvider.SetGraph(BuildSceneGraph(srid: sr.Wkid, accessPolicy: accessPolicy, fields: fields));
    }

    private SceneTilesPublishExecutor BuildExecutor(SceneGenerationServerOptions serverOptions)
        => new(
            _featureSource,
            _metadataProvider,
            new TestHostEnvironment(),
            Options.Create(serverOptions),
            NullLogger<SceneTilesPublishExecutor>.Instance,
            _registration);

    private SceneTilesPublishExecutor BuildExecutor(ICloudFileStorage storage)
        => new(
            _featureSource,
            _metadataProvider,
            new TestHostEnvironment(),
            Options.Create(new SceneGenerationServerOptions
            {
                OutputRoot = _outputRoot,
                MaxFeatureCount = 50_000,
                GeneratorTag = "honua-test-generator/1.0"
            }),
            NullLogger<SceneTilesPublishExecutor>.Instance,
            _registration,
            storage);

    private static List<SceneFeature> PointGrid(int cols, int rows)
    {
        // Distinct single-vertex point features spread across the layer bounds
        // so the quadtree subdivides into many leaves.
        const double west = -122.5, south = 37.7, east = -122.4, north = 37.8;
        var lonStep = (east - west) / (cols + 1);
        var latStep = (north - south) / (rows + 1);
        var features = new List<SceneFeature>(cols * rows);
        var id = 1;
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                var lon = west + lonStep * (c + 1);
                var lat = south + latStep * (r + 1);
                features.Add(new SceneFeature
                {
                    Id = id,
                    Geometry = new SceneFeatureGeometry
                    {
                        Kind = SceneGeometryKind.Point,
                        Vertices = [new SceneVertex(lon, lat, 10.0)]
                    },
                    Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["name"] = "p" + id.ToString(CultureInfo.InvariantCulture),
                        ["height"] = 10
                    }
                });
                id++;
            }
        }
        return features;
    }

    private void SetResourceExtrusion(MetadataV2ExtrusionInfo extrusion)
        => _metadataProvider.SetGraph(BuildSceneGraph(extrusion));

    private void SetResourceSymbology(Symbology3D symbology)
        => _metadataProvider.SetGraph(BuildSceneGraph(symbology: symbology));

    private static MetadataV2Graph BuildSceneGraph(
        MetadataV2ExtrusionInfo? extrusion = null,
        Symbology3D? symbology = null,
        AccessPolicy? accessPolicy = null,
        int srid = 4326,
        string resourceName = "Buildings",
        IReadOnlyList<MetadataV2Field>? fields = null)
    {
        const string resourceId = "res-layer-7";
        const string bindingId = "binding-layer-7";

        return new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = resourceId, Name = resourceName },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    StorageBindingIds = [bindingId],
                    SchemaFields = BuildMetadataFields(fields),
                    Spatial = new MetadataV2ObjectSpatial
                    {
                        SpatialReference = new MetadataV2SpatialReference
                        {
                            Srid = srid,
                            Crs = $"EPSG:{srid.ToString(CultureInfo.InvariantCulture)}",
                            IsGeographic = srid == 4326
                        },
                        GeometryType = MetadataV2GeometryType.Polygon,
                        PrimaryGeometryField = "shape"
                    },
                    Extrusion = extrusion,
                    Symbology3D = symbology,
                    AccessPolicy = accessPolicy
                }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
                    ResourceId = resourceId,
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = $"features:{LayerId}",
                    StorageLayerId = LayerId
                }
            ]
        };
    }

    private static MetadataV2Field[] BuildMetadataFields(IReadOnlyList<MetadataV2Field>? fields)
    {
        fields ??=
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Length = null, Nullable = false },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Length = null, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 64, Nullable = true },
            new MetadataV2Field { Name = "height", Type = MetadataV2FieldType.Integer, Length = null, Nullable = true },
            new MetadataV2Field { Name = "base", Type = MetadataV2FieldType.Integer, Length = null, Nullable = true }
        ];

        return fields.Select(field => new MetadataV2Field
        {
            Name = field.Name,
            Type = field.Type switch
            {
                MetadataV2FieldType.Integer => MetadataV2FieldType.Integer,
                MetadataV2FieldType.BigInteger => MetadataV2FieldType.BigInteger,
                MetadataV2FieldType.Double => MetadataV2FieldType.Double,
                MetadataV2FieldType.Float => MetadataV2FieldType.Float,
                MetadataV2FieldType.String => MetadataV2FieldType.String,
                MetadataV2FieldType.Geometry => MetadataV2FieldType.Geometry,
                _ => MetadataV2FieldType.Unknown
            },
            Nullable = field.Nullable,
            Length = field.Length
        }).ToArray();
    }

    private static List<SceneFeature> SamplePolygonsWithoutZ()
    {
        // Models a 2D PostGIS layer streamed without ST_Force3D: every
        // vertex has Height=null so SawAnyHeight stays false and the
        // executor's flat-Z=0 warning fires.
        var ring = new[]
        {
            new SceneVertex(-122.5, 37.7, null),
            new SceneVertex(-122.4, 37.7, null),
            new SceneVertex(-122.4, 37.8, null),
            new SceneVertex(-122.5, 37.8, null),
            new SceneVertex(-122.5, 37.7, null)
        };
        return new List<SceneFeature>
        {
            new()
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = ring },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "flat",
                    ["height"] = 0
                }
            }
        };
    }

    private static List<SceneFeature> SamplePolygons(double? baseHeight = null)
    {
        var ringA = new[]
        {
            new SceneVertex(-122.5, 37.7, 0),
            new SceneVertex(-122.4, 37.7, 0),
            new SceneVertex(-122.4, 37.8, 0),
            new SceneVertex(-122.5, 37.8, 0),
            new SceneVertex(-122.5, 37.7, 0)
        };
        var ringB = new[]
        {
            new SceneVertex(-122.49, 37.71, 0),
            new SceneVertex(-122.41, 37.71, 0),
            new SceneVertex(-122.41, 37.79, 0),
            new SceneVertex(-122.49, 37.79, 0),
            new SceneVertex(-122.49, 37.71, 0)
        };
        var attrsA = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = "alpha",
            ["height"] = 25
        };
        var attrsB = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = "beta",
            ["height"] = 50
        };
        if (baseHeight is { } b)
        {
            attrsA["base"] = b;
            attrsB["base"] = b;
        }
        return new List<SceneFeature>
        {
            new()
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = ringA },
                Attributes = attrsA
            },
            new()
            {
                Id = 2,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = ringB },
                Attributes = attrsB
            }
        };
    }

    private static List<SceneFeature> DownwardExtrusionPolygons()
    {
        // baseHeight defaults to 0 (no BaseHeightField set on the layer);
        // negative height values produce a prism that descends below ground.
        var ringA = new[]
        {
            new SceneVertex(-122.5, 37.7, 0),
            new SceneVertex(-122.4, 37.7, 0),
            new SceneVertex(-122.4, 37.8, 0),
            new SceneVertex(-122.5, 37.8, 0),
            new SceneVertex(-122.5, 37.7, 0)
        };
        var ringB = new[]
        {
            new SceneVertex(-122.49, 37.71, 0),
            new SceneVertex(-122.41, 37.71, 0),
            new SceneVertex(-122.41, 37.79, 0),
            new SceneVertex(-122.49, 37.79, 0),
            new SceneVertex(-122.49, 37.71, 0)
        };
        return new List<SceneFeature>
        {
            new()
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = ringA },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "basement-a",
                    ["height"] = -25
                }
            },
            new()
            {
                Id = 2,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = ringB },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "basement-b",
                    ["height"] = -50
                }
            }
        };
    }

    private static List<SceneFeature> MixedKindFeatures()
    {
        // Layer mixes a polygon with a point — would silently fail during
        // GLB build with ArgumentException ("All features in a tile must
        // share the same geometry kind") before the executor's pre-check.
        var polygonRing = new[]
        {
            new SceneVertex(-122.5, 37.7, 0),
            new SceneVertex(-122.4, 37.7, 0),
            new SceneVertex(-122.4, 37.8, 0),
            new SceneVertex(-122.5, 37.8, 0),
            new SceneVertex(-122.5, 37.7, 0)
        };
        return new List<SceneFeature>
        {
            new()
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = polygonRing },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "polygon-feature",
                    ["height"] = 12
                }
            },
            new()
            {
                Id = 2,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Point,
                    Vertices = new[] { new SceneVertex(-122.45, 37.75, 0) }
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "point-feature",
                    ["height"] = 0
                }
            }
        };
    }

    private static List<SceneFeature> DegeneratePolygons()
    {
        // Every "polygon" has only two distinct vertices (closed-ring with
        // first==last counts as 2 distinct), which falls below the 3-vertex
        // minimum the GLB writer needs to emit any triangle.
        var ring = new[]
        {
            new SceneVertex(-122.5, 37.7, 0),
            new SceneVertex(-122.4, 37.7, 0),
            new SceneVertex(-122.5, 37.7, 0)
        };
        return new List<SceneFeature>
        {
            new()
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = ring },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "degenerate-1",
                    ["height"] = 0
                }
            }
        };
    }

    private static List<SceneFeature> DegenerateLineStrings()
    {
        // Single-vertex "lines" cannot emit any edges; every feature is
        // degenerate, so the executor must reject before the build phase.
        return new List<SceneFeature>
        {
            new()
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.LineString,
                    Vertices = new[] { new SceneVertex(-122.5, 37.7, 0) }
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "single-vertex",
                    ["height"] = 0
                }
            }
        };
    }

    private static List<SceneFeature> ValidLinesWithDegenerateCluster()
    {
        // Two-vertex valid lines spread across most of the bounds (enough to force
        // subdivision under a low MaxFeaturesPerTile) PLUS a tight cluster of
        // single-vertex (degenerate) lines pinned to one corner so they all
        // centroid into the SAME quadtree leaf, isolated from every valid feature.
        // The whole layer shares SceneGeometryKind.LineString (a v1 requirement).
        const double west = -122.5, south = 37.7, east = -122.4, north = 37.8;
        var features = new List<SceneFeature>();
        var id = 1;

        // 100 valid lines on a 10x10 grid over the lower-left 80% of the bounds,
        // deliberately avoiding the top-right corner reserved for the cluster.
        const int cols = 10, rows = 10;
        var lonStep = (east - west) * 0.8 / (cols + 1);
        var latStep = (north - south) * 0.8 / (rows + 1);
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                var lon = west + lonStep * (c + 1);
                var lat = south + latStep * (r + 1);
                features.Add(new SceneFeature
                {
                    Id = id,
                    Geometry = new SceneFeatureGeometry
                    {
                        Kind = SceneGeometryKind.LineString,
                        Vertices = new[]
                        {
                            new SceneVertex(lon, lat, 0),
                            new SceneVertex(lon + lonStep * 0.25, lat + latStep * 0.25, 0)
                        }
                    },
                    Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["name"] = "line" + id.ToString(CultureInfo.InvariantCulture),
                        ["height"] = 0
                    }
                });
                id++;
            }
        }

        // 60 degenerate single-vertex lines clustered in the top-right corner.
        var clusterLon = east - (east - west) * 0.01;
        var clusterLat = north - (north - south) * 0.01;
        for (var i = 0; i < 60; i++)
        {
            features.Add(new SceneFeature
            {
                Id = id,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.LineString,
                    Vertices = new[] { new SceneVertex(clusterLon, clusterLat, 0) }
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "degenerate" + id.ToString(CultureInfo.InvariantCulture),
                    ["height"] = 0
                }
            });
            id++;
        }

        return features;
    }

    private static PublishIntent BuildIntent(
        string? sceneId = null,
        string? displayName = null,
        string? editionGate = null,
        int? cacheMaxAgeSeconds = null)
    {
        var config = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(sceneId))
        {
            config[SceneTilesPublishExecutor.TargetConfigSceneId] = sceneId;
        }
        if (!string.IsNullOrEmpty(displayName))
        {
            config[SceneTilesPublishExecutor.TargetConfigDisplayName] = displayName;
        }
        if (!string.IsNullOrEmpty(editionGate))
        {
            config[SceneTilesPublishExecutor.TargetConfigEditionGate] = editionGate;
        }
        if (cacheMaxAgeSeconds is { } cache)
        {
            config[SceneTilesPublishExecutor.TargetConfigCacheMaxAge] =
                cache.ToString(CultureInfo.InvariantCulture);
        }
        return PublishIntent.CreateDraft(
            intentId: Guid.NewGuid().ToString("N"),
            sourceKind: PublishSourceKind.FeatureLayer,
            sourceId: LayerId.ToString(CultureInfo.InvariantCulture),
            targetKind: PublishTargetKind.SceneService,
            targetConfig: config);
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

    private static string ExtractJsonChunk(byte[] glb)
    {
        var jsonLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12, 4));
        return Encoding.UTF8.GetString(glb.AsSpan(20, jsonLength)).TrimEnd('\0', ' ');
    }

}
