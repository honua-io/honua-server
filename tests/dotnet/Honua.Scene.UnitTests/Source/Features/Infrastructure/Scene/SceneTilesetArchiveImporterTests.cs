// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Infrastructure.Scene;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneTilesetArchiveImporterTests : IDisposable
{
    private readonly string _outputRoot;
    private readonly StubRegistrationService _registration;
    private readonly SceneTilesetArchiveImporter _importer;

    public SceneTilesetArchiveImporterTests()
    {
        _outputRoot = Path.Join(Path.GetTempPath(), $"honua-archive-{Guid.NewGuid():N}");
        _registration = new StubRegistrationService();
        var options = Options.Create(new SceneGenerationServerOptions
        {
            OutputRoot = _outputRoot,
            GeneratorTag = "honua-test-generator/1.0",
        });

        _importer = new SceneTilesetArchiveImporter(
            new TestHostEnvironment(),
            options,
            NullLogger<SceneTilesetArchiveImporter>.Instance,
            SceneJobTestSupport.CreateBudget(),
            _registration);
    }

    private SceneTilesetArchiveImporter CreateImporter(SceneBudgetOptions budgets)
        => new(
            new TestHostEnvironment(),
            Options.Create(new SceneGenerationServerOptions { OutputRoot = _outputRoot, Budgets = budgets }),
            NullLogger<SceneTilesetArchiveImporter>.Instance,
            SceneJobTestSupport.CreateBudget(budgets),
            _registration);

    private static ArchiveCopyContext CreateCopyContext(Stream entry, string destinationPath, SceneJobLease job) => new()
    {
        EntryStream = entry,
        RelativePath = Path.GetFileName(destinationPath),
        CompressedLength = 1024,
        DestinationPath = destinationPath,
        FileCount = 1,
        TotalBytes = 0,
        Limits = SceneTilesetArchiveImportOptions.Default,
        Job = job,
        Buffer = new byte[8192]
    };

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        using var entry = archive.CreateEntry(name).Open();
        entry.Write(bytes);
    }

    public void Dispose()
    {
        if (Directory.Exists(_outputRoot))
        {
            Directory.Delete(_outputRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task ImportAsync_ValidZipArchive_PromotesAndRegistersScene()
    {
        var glb = BuildSampleGlb();
        var tilesetJson = BuildSampleTilesetJson("tiles/0.glb");
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(tilesetJson)),
            ("tiles/0.glb", glb));

        var outcome = await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "pre-tiled-zip", DisplayName: "Pre-Tiled Zip"),
            CancellationToken.None);

        outcome.SceneId.Should().Be("pre-tiled-zip");
        outcome.TilesetFileName.Should().Be("tileset.json");
        outcome.TilesetVersion.Should().Be("1.1");
        outcome.FileCount.Should().Be(2);
        outcome.TotalBytes.Should().Be(Encoding.UTF8.GetByteCount(tilesetJson) + glb.Length);
        outcome.Extent.Should().NotBeNull();
        outcome.Extent!.XMin.Should().BeApproximately(-157.86, 1e-3);
        outcome.Extent.YMin.Should().BeApproximately(21.30, 1e-3);

        File.Exists(Path.Join(outcome.AssetRoot, "tileset.json")).Should().BeTrue();
        File.Exists(Path.Join(outcome.AssetRoot, "tiles", "0.glb")).Should().BeTrue();
        Directory.GetDirectories(_outputRoot, ".staging-*").Should().BeEmpty();

        _registration.Records.Should().ContainSingle();
        _registration.Records[0].Id.Should().Be("pre-tiled-zip");
        _registration.Records[0].DatasetType.Should().Be(SceneDatasetType.HostedTiles);
    }

    [UnitTest]
    public async Task ImportAsync_ThreeTzArchiveWithIndexAndWrapperFolder_UnwrapsAndIgnores3TzIndex()
    {
        var glb = BuildSampleGlb();
        var tilesetJson = BuildSampleTilesetJson("0.glb");
        var zip = CreateZip(
            ("@3dtilesIndex1@", new byte[] { 1, 2, 3, 4 }),
            ("nested-root/tileset.json", Encoding.UTF8.GetBytes(tilesetJson)),
            ("nested-root/0.glb", glb));

        var outcome = await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "three-tz-scene"),
            CancellationToken.None);

        outcome.FileCount.Should().Be(2);
        File.Exists(Path.Join(outcome.AssetRoot, "tileset.json")).Should().BeTrue();
        File.Exists(Path.Join(outcome.AssetRoot, "0.glb")).Should().BeTrue();
        File.Exists(Path.Join(outcome.AssetRoot, "@3dtilesIndex1@")).Should().BeFalse();
    }

    [UnitTest]
    public async Task ImportAsync_ZipSlipTraversal_RejectsAndCleansStaging()
    {
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("0.glb"))),
            ("../escape.glb", BuildSampleGlb()));

        var act = async () => await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "zip-slip"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        _registration.Records.Should().BeEmpty();
        if (Directory.Exists(_outputRoot))
        {
            Directory.GetDirectories(_outputRoot, ".staging-*").Should().BeEmpty();
        }
    }

    [UnitTest]
    public async Task ImportAsync_DisallowedExtension_RejectsArchive()
    {
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("0.glb"))),
            ("0.glb", BuildSampleGlb()),
            ("payload.exe", new byte[] { 0x4D, 0x5A }));

        var act = async () => await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "bad-ext"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().Contain("disallowed extension");
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ImportAsync_ExceedsFileBudget_IsAnOutputLimit()
    {
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("0.glb"))),
            ("0.glb", BuildSampleGlb()),
            ("extra.bin", new byte[] { 1 }));

        var importer = CreateImporter(new SceneBudgetOptions { MaxOutputObjects = 2 });
        var act = () => importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "too-many"), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.OutputObjects);
        refusal.Requested.Should().Be(3);
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ImportAsync_FolderEntriesOverFileBudget_IsAnOutputLimit()
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < 5; i++)
            {
                archive.CreateEntry($"dir{i}/");
            }

            var entry = archive.CreateEntry("tileset.json", CompressionLevel.Optimal);
            using var stream = entry.Open();
            var bytes = Encoding.UTF8.GetBytes(BuildSampleTilesetJson("0.glb"));
            stream.Write(bytes, 0, bytes.Length);
        }

        var importer = CreateImporter(new SceneBudgetOptions { MaxOutputObjects = 4 });
        var act = () => importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(memory.ToArray(), SceneId: "too-many-dirs"), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.OutputObjects);
        refusal.Requested.Should().Be(6);
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ImportAsync_CompressionRatioBomb_RejectsArchive()
    {
        var bombPayload = new byte[2 * 1024 * 1024];
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("bomb.bin"))),
            ("bomb.bin", bombPayload));

        var act = async () => await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "ratio-bomb"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().Contain("compression ratio");
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task CopyBoundedAsync_ActualBytesExceedCompressionRatio_ThrowsValidationException()
    {
        Directory.CreateDirectory(_outputRoot);
        var destination = Path.Join(_outputRoot, "bomb.bin");
        await using var stream = new MemoryStream(new byte[32 * 1024]);
        var copyContext = CreateCopyContext(stream, destination, await SceneJobTestSupport.AdmitAsync()) with { CompressedLength = 100 };

        var act = () => SceneTilesetArchiveEntryCopier.CopyBoundedAsync(copyContext, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().Contain("compression ratio");
    }

    [UnitTest]
    public async Task ImportAsync_FileBudgetRaised_AcceptsMoreEntriesThanTheDefault()
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i <= new SceneBudgetOptions().MaxOutputObjects; i++)
            {
                archive.CreateEntry($"dir{i}/");
            }

            WriteEntry(archive, "tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("0.glb")));
            WriteEntry(archive, "0.glb", BuildSampleGlb());
        }

        var importer = CreateImporter(new SceneBudgetOptions { MaxOutputObjects = 20_000 });
        var outcome = await importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(memory.ToArray(), SceneId: "many-entries"), CancellationToken.None);

        outcome.SceneId.Should().Be("many-entries");
    }

    [UnitTheory]
    [InlineData(1024, true)]
    [InlineData(512, false)]
    public async Task CopyBoundedAsync_RunningTotal_IsHeldToTheConfiguredByteBudget(long budgetMebibytes, bool expectAccepted)
    {
        const long mebibyte = 1024 * 1024;
        Directory.CreateDirectory(_outputRoot);
        await using var stream = new MemoryStream(new byte[1024]);
        var job = await SceneJobTestSupport.AdmitAsync(new SceneBudgetOptions { MaxOutputBytes = budgetMebibytes * mebibyte });
        var copyContext = CreateCopyContext(stream, Path.Join(_outputRoot, "tile.bin"), job) with { TotalBytes = 600 * mebibyte };

        var act = () => SceneTilesetArchiveEntryCopier.CopyBoundedAsync(copyContext, CancellationToken.None);

        if (expectAccepted)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            (await act.Should().ThrowAsync<SceneLimitExceededException>())
                .Which.Diagnostic.Limit.Should().Be(SceneLimit.OutputBytes);
        }
    }

    [UnitTest]
    public async Task ImportAsync_ExceedsSingleEntryCap_RejectsZipBomb()
    {
        var compressiblePayload = new byte[64 * 1024];
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("big.bin"))),
            ("big.bin", compressiblePayload));

        var limits = new SceneTilesetArchiveImportOptions(MaxSingleEntryBytes: 4096);
        var act = async () => await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "zip-bomb", Limits: limits),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().StartWith(SceneGenerationErrorCodes.OptionsInvalid);
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ImportAsync_MissingReferencedTileContent_RejectsArchive()
    {
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("tiles/missing.glb"))));

        var act = async () => await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "missing-tile"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().Contain("missing content file");
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ImportAsync_DuplicateSceneId_ThrowsRegistrationConflict()
    {
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("0.glb"))),
            ("0.glb", BuildSampleGlb()));

        await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "dup-archive"),
            CancellationToken.None);

        var act = async () => await _importer.ImportAsync(
            new SceneTilesetArchiveImportRequest(zip, SceneId: "dup-archive"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().StartWith(SceneGenerationErrorCodes.SceneRegistrationConflict);
    }

    [UnitTest]
    public async Task ImportAsync_ExternalTileset_ResolvesContentRelativeToItsDocument()
    {
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("nested/child.json"))),
            ("nested/child.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("../shared/tile.glb"))),
            ("shared/tile.glb", BuildSampleGlb()));

        await _importer.ImportAsync(new(zip, SceneId: "nested-valid"), CancellationToken.None);

        _registration.Records.Should().ContainSingle();
    }

    [UnitTheory]
    [InlineData("missing.glb", "missing content file")]
    [InlineData("TILE.glb", "missing content file")]
    [InlineData("../tileset.json", "cycle")]
    [InlineData("../../tile.glb", "safe archive-relative path")]
    public async Task ImportAsync_InvalidExternalTileset_RejectsArchive(string contentUri, string error)
    {
        var zip = CreateZip(
            ("tileset.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson("nested/child.json"))),
            ("nested/child.json", Encoding.UTF8.GetBytes(BuildSampleTilesetJson(contentUri))),
            ("nested/tile.glb", BuildSampleGlb()));

        var act = () => _importer.ImportAsync(new(zip, SceneId: "nested-invalid"), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Message.Should().Contain(error);
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task UploadTreeAsync_ConcurrentPublicationsForSameScene_UseSeparateAssetKeys()
    {
        Directory.CreateDirectory(_outputRoot);
        await File.WriteAllTextAsync(Path.Join(_outputRoot, "tileset.json"), "{}");
        var storage = new InMemoryCloudFileStorage();
        var upload = new SceneAssetUpload { Storage = storage, StagingDirectory = _outputRoot, OutputDirectory = _outputRoot, SceneId = "publish-race" };
        var first = await SceneJobTestSupport.AdmitAsync();
        var second = await SceneJobTestSupport.AdmitAsync();

        var prefixes = await Task.WhenAll(
            SceneAssetStorageUploader.UploadTreeAsync(upload, first, CancellationToken.None),
            SceneAssetStorageUploader.UploadTreeAsync(upload, second, CancellationToken.None));

        prefixes.Should().Equal($"scenes/publish-race/{first.DatasetId:N}", $"scenes/publish-race/{second.DatasetId:N}");
        storage.Keys.Should().Contain($"scenes/publish-race/{first.DatasetId:N}/tileset.json");
        storage.Keys.Should().Contain($"scenes/publish-race/{second.DatasetId:N}/tileset.json");
    }

    [UnitTest]
    public async Task ImportAsync_WideFlatBox_TakesTheLowestHeightFromTheBottomFaceCentre()
    {
        const double equatorRadius = 6_378_137.0;
        var tilesetJson = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $$"""
            {
              "asset": { "version": "1.1" },
              "geometricError": 100.0,
              "root": {
                "boundingVolume": { "box": [{{equatorRadius}}, 0, 0, 0, 50000, 0, 0, 0, 50000, 10, 0, 0] },
                "geometricError": 0.0,
                "content": { "uri": "tiles/0.glb" }
              }
            }
            """);
        var zip = CreateZip(("tileset.json", Encoding.UTF8.GetBytes(tilesetJson)), ("tiles/0.glb", BuildSampleGlb()));

        var outcome = await _importer.ImportAsync(new SceneTilesetArchiveImportRequest(zip, SceneId: "wide-box"), CancellationToken.None);

        outcome.Extent!.ZMin.Should().BeApproximately(-10.0, 0.5);
    }

    private static byte[] BuildSampleGlb()
        => ObjToGlbConverter.Convert(Encoding.UTF8.GetBytes("v 0 0 0\nv 10 0 0\nv 0 10 0\nf 1 2 3\n")).GlbBytes;

    private static string BuildSampleTilesetJson(string contentUri)
    {
        const double degToRad = Math.PI / 180.0;
        var west = -157.86 * degToRad;
        var south = 21.30 * degToRad;
        var east = -157.85 * degToRad;
        var north = 21.31 * degToRad;
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $$"""
            {
              "asset": { "version": "1.1" },
              "geometricError": 100.0,
              "root": {
                "boundingVolume": { "region": [{{west}}, {{south}}, {{east}}, {{north}}, 0.0, 25.0] },
                "geometricError": 100.0,
                "refine": "ADD",
                "children": [
                  {
                    "boundingVolume": { "region": [{{west}}, {{south}}, {{east}}, {{north}}, 0.0, 25.0] },
                    "geometricError": 0.0,
                    "content": { "uri": "{{contentUri}}" }
                  }
                ]
              }
            }
            """);
    }

    private static byte[] CreateZip(params (string EntryName, byte[] Content)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }

        return memory.ToArray();
    }
}
