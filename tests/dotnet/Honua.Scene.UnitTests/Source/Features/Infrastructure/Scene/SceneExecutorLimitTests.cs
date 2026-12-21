// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Scene.Bim;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.PointCloud;
using Honua.Infrastructure.Scene;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneExecutorLimitTests : IDisposable
{
    private readonly string _outputRoot = Path.Join(Path.GetTempPath(), $"honua-scene-limits-{Guid.NewGuid():N}");
    private readonly RecordingSceneJobLedger _ledger = new();
    private readonly InMemoryCloudFileStorage _storage = new();
    private readonly StubRegistrationService _registration = new();

    public void Dispose()
    {
        if (Directory.Exists(_outputRoot))
        {
            Directory.Delete(_outputRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task ImportAsync_DeclaredEntriesOverBudget_WritesNoFiles()
    {
        var importer = CreateImporter(new SceneBudgetOptions { MaxOutputBytes = 4096 });

        var act = () => importer.ImportAsync(new(CreateZip(new byte[64 * 1024]), SceneId: "too-big"), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.OutputBytes);
        refusal.Requested.Should().Be((64 * 1024) + 2);
        _storage.Keys.Should().BeEmpty();
        FilesUnderOutputRoot().Should().BeEmpty();
        _ledger.Closures.Should().ContainSingle().Which.OutputReclaimed.Should().BeTrue();
    }

    [UnitTest]
    public async Task IngestAsync_HeaderOverPointLimit_PublishesNothing()
    {
        var options = OptionsFor(new SceneBudgetOptions { MaxPointCount = 3 });
        var executor = new PointCloudScenePublishExecutor(
            new TestHostEnvironment(), options, NullLogger<PointCloudScenePublishExecutor>.Instance,
            BudgetFor(options), _registration, _storage);

        var act = () => executor.IngestAsync(
            new PointCloudSceneIngestRequest(PointCloudSceneFixtures.ColoredGridGeographic()), CancellationToken.None);

        (await act.Should().ThrowAsync<SceneLimitExceededException>())
            .Which.Diagnostic.Code.Should().Be(SceneGenerationErrorCodes.PointLimitExceeded);
        _storage.Keys.Should().BeEmpty();
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task IngestAsync_CopcHeaderOverPointLimit_PublishesNothing()
    {
        var options = OptionsFor(new SceneBudgetOptions { MaxPointCount = 2 });
        var executor = new CopcScenePublishExecutor(
            new TestHostEnvironment(), options, NullLogger<CopcScenePublishExecutor>.Instance,
            BudgetFor(options), _registration, _storage);
        var source = await File.ReadAllBytesAsync(RepositoryPaths.Resolve(
            "tests", "dotnet", "Honua.Worker.Gdal.Tests", "Fixtures", "PointCloudProof", "genuine-7.copc.laz"));

        var act = () => executor.IngestAsync(new CopcSceneIngestRequest(source), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.PointCount);
        refusal.Requested.Should().Be(3);
        _storage.Keys.Should().BeEmpty();
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task IngestAsync_PointCloudTilesOverBudget_StopsAtTheFirstTileOverIt()
    {
        var options = OptionsFor(new SceneBudgetOptions { MaxOutputObjects = 2 });
        options.Value.MaxFeaturesPerTile = 32;
        options.Value.InteriorSampleCount = 16;
        var executor = new PointCloudScenePublishExecutor(
            new TestHostEnvironment(), options, NullLogger<PointCloudScenePublishExecutor>.Instance,
            BudgetFor(options), _registration, _storage);

        var act = () => executor.IngestAsync(
            new PointCloudSceneIngestRequest(PointCloudSceneFixtures.ColoredGridGeographic()), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.OutputObjects);
        refusal.Requested.Should().Be(3);
        FilesUnderOutputRoot().Should().BeEmpty();
    }

    [UnitTest]
    public void Build_CancelledAfterTheFirstTile_BuildsNoMoreTiles()
    {
        var source = PointCloudSceneFixtures.ColoredGridGeographic();
        var header = LasPointCloudReader.ReadHeader(source);
        var points = LasPointCloudReader.ReadPoints(source, header).ToList();
        using var cancellation = new CancellationTokenSource();
        var tilesBuilt = 0;
        var options = new PointCloudTilingOptions
        {
            MaxPointsPerTile = 32,
            OnTileBuilt = (tileCount, _) =>
            {
                tilesBuilt = tileCount;
                cancellation.Cancel();
            }
        };

        var act = () => PointCloudTilesetBuilder.Build(
            points, (x, y, z) => (x, y, z), options, cancellationToken: cancellation.Token);

        act.Should().Throw<OperationCanceledException>();
        tilesBuilt.Should().Be(1);
    }

    [UnitTest]
    public void ReadPoints_Cancelled_StopsReading()
    {
        var source = PointCloudSceneFixtures.ColoredGridGeographic();
        var header = LasPointCloudReader.ReadHeader(source);

        var act = () => LasPointCloudReader.ReadPoints(source, header, new CancellationToken(canceled: true)).ToList();

        act.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void CityGmlConversion_Cancelled_StopsParsingAndBuilding()
    {
        var document = CityGmlSceneFixtures.SingleBuildingGeographic();
        var cancelled = new CancellationToken(canceled: true);

        var parse = () => CityGmlReader.Read(document, cancelled);
        var build = () => BuildingSceneLayerBuilder.Build(
            CityGmlReader.Read(document), (x, y, z) => (x, y, z), cancellationToken: cancelled);

        parse.Should().Throw<OperationCanceledException>();
        build.Should().Throw<OperationCanceledException>();
    }

    private SceneTilesetArchiveImporter CreateImporter(SceneBudgetOptions budgets)
    {
        var options = OptionsFor(budgets);
        return new SceneTilesetArchiveImporter(
            new TestHostEnvironment(), options, NullLogger<SceneTilesetArchiveImporter>.Instance,
            BudgetFor(options), _registration, _storage);
    }

    private IOptions<SceneGenerationServerOptions> OptionsFor(SceneBudgetOptions budgets)
        => Options.Create(new SceneGenerationServerOptions { OutputRoot = _outputRoot, Budgets = budgets });

    private SceneJobBudget BudgetFor(IOptions<SceneGenerationServerOptions> options)
        => new(SceneJobTestSupport.CreateControl(options.Value.Budgets, _ledger));

    private string[] FilesUnderOutputRoot()
        => Directory.Exists(_outputRoot)
            ? Directory.GetFiles(_outputRoot, "*", SearchOption.AllDirectories)
            : [];

    private static byte[] CreateZip(byte[] payload)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "tileset.json", Encoding.UTF8.GetBytes("{}"));
            Write(zip, "big.glb", payload);
        }

        return buffer.ToArray();
    }

    private static void Write(ZipArchive zip, string name, byte[] bytes)
    {
        using var entry = zip.CreateEntry(name).Open();
        entry.Write(bytes);
    }
}
