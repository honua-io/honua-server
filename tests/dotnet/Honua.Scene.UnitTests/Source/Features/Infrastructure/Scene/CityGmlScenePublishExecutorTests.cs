// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class CityGmlScenePublishExecutorTests : IDisposable
{
    private readonly string _outputRoot;
    private readonly StubRegistrationService _registration;
    private readonly CityGmlScenePublishExecutor _executor;

    public CityGmlScenePublishExecutorTests()
    {
        _outputRoot = Path.Join(Path.GetTempPath(), $"honua-citygml-{Guid.NewGuid():N}");
        _registration = new StubRegistrationService();

        var options = Options.Create(new SceneGenerationServerOptions
        {
            OutputRoot = _outputRoot,
            GeneratorTag = "honua-test-generator/1.0"
        });

        _executor = new CityGmlScenePublishExecutor(
            new TestHostEnvironment(),
            options,
            NullLogger<CityGmlScenePublishExecutor>.Instance,
            SceneJobTestSupport.CreateBudget(),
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
    public async Task Ingest_SingleBuilding_WritesServableTilesetAndRegistersDataset()
    {
        var outcome = await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(
                CityGmlSceneFixtures.SingleBuildingGeographic(),
                SceneId: "bim-tower",
                DisplayName: "BIM Tower",
                EditionGate: "enterprise"),
            CancellationToken.None);

        outcome.SceneId.Should().Be("bim-tower");
        outcome.BuildingCount.Should().Be(1);
        outcome.SurfaceCount.Should().Be(4, "ground + roof + two walls each emit one BSL component.");
        outcome.TileCount.Should().Be(1);
        outcome.Disciplines.Should().Contain("Architectural").And.Contain("Structural");

        // The tileset.json and the GLB tile must exist under the promoted asset
        // root so the standard scene serving path can stream them.
        File.Exists(Path.Join(outcome.AssetRoot, "tileset.json")).Should().BeTrue();
        File.Exists(Path.Join(outcome.AssetRoot, "building_0000.glb")).Should().BeTrue();

        // No staging directory should survive a successful promotion.
        Directory.GetDirectories(_outputRoot, ".staging-*").Should().BeEmpty();

        _registration.Records.Should().ContainSingle();
        var record = _registration.Records[0];
        record.Id.Should().Be("bim-tower");
        record.Name.Should().Be("BIM Tower");
        record.AssetRoot.Should().Be(outcome.AssetRoot);
        record.TilesetFileName.Should().Be("tileset.json");
        record.DatasetType.Should().Be(SceneDatasetType.HostedTiles);
        record.Crs.Should().Be("EPSG:4979");
        await AssertHeightsMatchTheTilesetRegionAsync(record);
        record.EditionGate.Should().Be("enterprise");
        record.IsPublic.Should().BeTrue();
        record.RequiresAuth.Should().BeFalse();
        record.Status.Should().Be(SceneDatasetStatus.Active);
    }

    [UnitTest]
    public async Task Ingest_SameDocumentTwice_ProducesByteIdenticalTiles()
    {
        var first = await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(CityGmlSceneFixtures.SingleBuildingGeographic(), SceneId: "det-a"),
            CancellationToken.None);
        var second = await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(CityGmlSceneFixtures.SingleBuildingGeographic(), SceneId: "det-b"),
            CancellationToken.None);

        var glb1 = await File.ReadAllBytesAsync(Path.Join(first.AssetRoot, "building_0000.glb"));
        var glb2 = await File.ReadAllBytesAsync(Path.Join(second.AssetRoot, "building_0000.glb"));
        glb1.Should().Equal(glb2, "identical CityGML input must produce byte-identical GLB output.");

        var tileset1 = await File.ReadAllBytesAsync(Path.Join(first.AssetRoot, "tileset.json"));
        var tileset2 = await File.ReadAllBytesAsync(Path.Join(second.AssetRoot, "tileset.json"));
        tileset1.Should().Equal(tileset2, "identical CityGML input must produce byte-identical tileset.json output.");
    }

    [UnitTest]
    public async Task Ingest_RequiresAuth_RegistersProtectedScene()
    {
        var outcome = await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(
                CityGmlSceneFixtures.SingleBuildingGeographic(),
                SceneId: "protected-bim",
                RequiresAuth: true),
            CancellationToken.None);

        outcome.SceneId.Should().Be("protected-bim");
        var record = _registration.Records.Single();
        record.RequiresAuth.Should().BeTrue();
        record.IsPublic.Should().BeFalse();
    }

    [UnitTest]
    public async Task Ingest_DuplicateSceneId_ThrowsRegistrationConflict()
    {
        await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(CityGmlSceneFixtures.SingleBuildingGeographic(), SceneId: "dup"),
            CancellationToken.None);

        var act = async () => await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(CityGmlSceneFixtures.SingleBuildingGeographic(), SceneId: "dup"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().StartWith(SceneGenerationErrorCodes.SceneRegistrationConflict);
    }

    [UnitTest]
    public async Task Ingest_ProjectedCrs_ThrowsLayerCrsUnknown()
    {
        var act = async () => await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(CityGmlSceneFixtures.SingleBuildingProjected(), SceneId: "projected"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().StartWith(SceneGenerationErrorCodes.LayerCrsUnknown);

        // A rejected ingest must not leave any registration or output behind.
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Ingest_InvalidCacheMaxAge_ThrowsOptionsInvalid()
    {
        var act = async () => await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(
                CityGmlSceneFixtures.SingleBuildingGeographic(),
                SceneId: "bad-cache",
                CacheMaxAgeSeconds: -1),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
    }

    [UnitTest]
    public async Task Ingest_PromotionFails_MarksActivityAsErrorAndRethrows()
    {
        // IngestAsync already starts a span but never marked it failed when the
        // stage -> register -> promote pipeline's final promote step throws. Force
        // Directory.Move to fail by pre-occupying the final path with a plain file (not a
        // directory), which is exactly what the promotion catch/compensation branch guards
        // against, and assert the span now carries ActivityStatusCode.Error.
        const string sceneId = "bim-promote-fail";
        Directory.CreateDirectory(_outputRoot);
        var finalDirectory = Path.Join(_outputRoot, sceneId);
        await File.WriteAllTextAsync(finalDirectory, "blocks Directory.Move");

        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HonuaTelemetry.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activities.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        // The listener is process-wide; parenting the call keeps spans from parallel tests out.
        using var testRoot = new Activity("citygml-promote-fail-test");
        testRoot.Start();
        var act = async () => await _executor.IngestAsync(
            new CityGmlSceneIngestRequest(CityGmlSceneFixtures.SingleBuildingGeographic(), SceneId: sceneId),
            CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();

        var span = activities.Should().ContainSingle(a =>
            a.TraceId == testRoot.TraceId &&
            a.OperationName == HonuaTelemetry.Activities.TileGeneration &&
            (string?)a.GetTagItem("honua.scene.source_kind") == "citygml").Which;
        span.Status.Should().Be(ActivityStatusCode.Error);
    }

    // The registered extent carries the same height range as the tileset's root bounding region.
    private static async Task AssertHeightsMatchTheTilesetRegionAsync(SceneDatasetRecord record)
    {
        using var tileset = JsonDocument.Parse(
            await File.ReadAllBytesAsync(Path.Join(record.AssetRoot, record.TilesetFileName)));
        var region = tileset.RootElement.GetProperty("root").GetProperty("boundingVolume").GetProperty("region");
        record.Extent!.ZMin.Should().Be(region[4].GetDouble());
        record.Extent.ZMax.Should().Be(region[5].GetDouble()).And.BeGreaterThan(record.Extent.ZMin!.Value);
    }
}
