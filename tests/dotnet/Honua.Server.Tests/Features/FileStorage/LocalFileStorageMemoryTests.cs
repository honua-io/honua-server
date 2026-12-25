// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.FileStorage;

[Collection(MemoryTestGroup.Name)]
public sealed class LocalFileStorageMemoryTests : IDisposable
{
    private const int StoredFiles = 4_000;
    private const long MaxHeldBytes = 512 * 1024;
    private readonly string _basePath = Path.Join(Path.GetTempPath(), $"honua-local-memory-{Guid.NewGuid():N}");
    private readonly IUploadProgressStore _progressStore = Substitute.For<IUploadProgressStore>();

    [UnitTest]
    public async Task UploadAsync_ManyFiles_HoldsNoMemoryForEachStoredFile()
    {
        var storage = CreateStorage();
        await StoreTileAsync(storage, "tiles/warm-up.mvt");
        var before = LiveBytes();

        for (var tile = 0; tile < StoredFiles; tile++)
        {
            await StoreTileAsync(storage, TileKey(tile));
        }

        (LiveBytes() - before).Should().BeLessThan(MaxHeldBytes);
        (await storage.DownloadBytesAsync(TileKey(StoredFiles - 1))).Should().Equal(1, 2, 3);
    }

    [UnitTest]
    public async Task Constructor_ManyStoredFiles_HoldsNoMemoryForEachStoredFile()
    {
        _ = CreateStorage();
        for (var tile = 0; tile < StoredFiles; tile++)
        {
            await WriteRecordAsync(TileKey(tile), TileKey(tile).Replace("/", "%2F", StringComparison.Ordinal));
        }

        var before = LiveBytes();
        var restarted = CreateStorage();

        (LiveBytes() - before).Should().BeLessThan(MaxHeldBytes);
        (await restarted.ExistsAsync(TileKey(0))).Should().BeTrue();
    }

    [UnitTest]
    public async Task ListFilesAsync_FolderAfterRestart_ReturnsTheNewestFilesOfThatFolder()
    {
        var storage = CreateStorage();
        foreach (var key in new[] { "exports/a/old.json", "exports/a/new.json", "exports/b/other.json" })
        {
            await StoreTileAsync(storage, key);
        }

        var generated = await storage.UploadAsync(new ByteArrayUploadRequest
        {
            Content = [1],
            FileName = "report.pdf",
            ContentType = "application/pdf",
            Folder = "exports/a",
        });

        var restarted = CreateStorage();

        (await restarted.ListFilesAsync("exports/a")).Select(static file => file.FileId)
            .Should().Equal(generated.File!.FileId, "exports/a/new.json", "exports/a/old.json");
        (await restarted.ListFilesAsync("exports/a", maxResults: 1)).Should().ContainSingle()
            .Which.FileId.Should().Be(generated.File.FileId);
        (await restarted.ListFilesAsync()).Should().HaveCount(4);
        (await restarted.ListFilesAsync("exports/missing")).Should().BeEmpty();
    }

    [UnitTest]
    public async Task DeleteBatchAsync_AfterRestart_DeletesOnlyThatBatch()
    {
        var storage = CreateStorage();
        await StoreTileAsync(storage, "tiles/kept.mvt");
        using var content = new MemoryStream([1]);
        var batch = await storage.UploadBatchAsync(new BatchUploadRequest
        {
            Files = [new BatchFileItem { Content = content, FileName = "a.bin", ContentType = "application/octet-stream" }],
        });

        var restarted = CreateStorage();

        (await restarted.DeleteBatchAsync(batch.BatchId)).Should().Be(1);
        (await restarted.ListFilesAsync()).Should().ContainSingle().Which.FileId.Should().Be("tiles/kept.mvt");
    }

    [UnitTest]
    public async Task Constructor_RecordWithAnUnescapedName_KeepsTheFileReadable()
    {
        await StoreTileAsync(CreateStorage(), "tiles/5/1.mvt");
        var records = Path.Join(_basePath, ".metadata");
        File.Move(Path.Join(records, "tiles%2F5%2F1.mvt.json"), Path.Join(records, "tiles_5_1.mvt.json"));

        var restarted = CreateStorage();

        (await restarted.DownloadBytesAsync("tiles/5/1.mvt")).Should().Equal(1, 2, 3);
        (await restarted.DeleteAsync("tiles/5/1.mvt")).Should().BeTrue();
        (await CreateStorage().ExistsAsync("tiles/5/1.mvt")).Should().BeFalse();
    }

    [UnitTest]
    public async Task GetMetadataAsync_IdThatNoFileCanHave_ReturnsNull()
    {
        var storage = CreateStorage();

        (await storage.GetMetadataAsync("a\0b")).Should().BeNull();
        (await storage.GetMetadataAsync(new string('a', 5_000))).Should().BeNull();
        (await storage.ExistsAsync("../../outside")).Should().BeFalse();
    }

    public void Dispose() => Directory.Delete(_basePath, recursive: true);

    private LocalFileStorage CreateStorage()
        => new(
            Options.Create(new LocalStorageOptions { BasePath = _basePath, CreateDirectoryIfNotExists = true }),
            NullLogger<LocalFileStorage>.Instance,
            _progressStore);

    private static string TileKey(int tile) => $"tiles/layer-1/14/{tile / 100}/{tile % 100}.mvt";

    private static async Task StoreTileAsync(LocalFileStorage storage, string key)
    {
        var stored = await storage.UploadAsync(new FileUploadRequest
        {
            Content = new MemoryStream([1, 2, 3]),
            FileName = Path.GetFileName(key),
            ContentType = "application/octet-stream",
            ObjectKeyOverride = key,
            TimeToLive = TimeSpan.FromHours(24),
        });
        stored.Success.Should().BeTrue();
    }

    private Task WriteRecordAsync(string fileId, string recordName)
        => File.WriteAllBytesAsync(
            Path.Join(_basePath, ".metadata", recordName + ".json"),
            JsonSerializer.SerializeToUtf8Bytes(
                new CloudFile
                {
                    FileId = fileId,
                    FileName = "tile.mvt",
                    StoragePath = fileId,
                    ContentType = "application/octet-stream",
                    SizeBytes = 3,
                    UploadedAt = DateTimeOffset.UtcNow,
                    ETag = "one",
                    Metadata = ImmutableDictionary<string, string>.Empty.Add("layer", "1"),
                    Provider = CloudStorageProvider.Local,
                },
                FileStorageJsonContext.Default.CloudFile));

    private long LiveBytes()
    {
        _progressStore.ClearReceivedCalls();
        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
