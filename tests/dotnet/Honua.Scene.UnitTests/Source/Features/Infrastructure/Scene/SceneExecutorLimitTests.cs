// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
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
            _registration, _storage, BudgetFor(options));

        var act = () => executor.IngestAsync(
            new PointCloudSceneIngestRequest(PointCloudSceneFixtures.ColoredGridGeographic()), CancellationToken.None);

        (await act.Should().ThrowAsync<SceneLimitExceededException>())
            .Which.Diagnostic.Code.Should().Be(SceneGenerationErrorCodes.PointLimitExceeded);
        _storage.Keys.Should().BeEmpty();
        _registration.Records.Should().BeEmpty();
    }

    private SceneTilesetArchiveImporter CreateImporter(SceneBudgetOptions budgets)
    {
        var options = OptionsFor(budgets);
        return new SceneTilesetArchiveImporter(
            new TestHostEnvironment(), options, NullLogger<SceneTilesetArchiveImporter>.Instance,
            _registration, _storage, BudgetFor(options));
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
