// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneObjectOriginReaderTests : IDisposable
{
    private const string Prefix = "scenes/city";
    private const string Tile = "tiles/deep/0.b3dm";
    private static readonly byte[] Payload = [.. Enumerable.Range(0, 1024).Select(i => (byte)(i % 251))];

    private readonly string _localRoot = Path.Join(Path.GetTempPath(), $"honua-origin-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_localRoot))
        {
            Directory.Delete(_localRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task OpenReadAsync_FullRead_ReadsOneObjectPinnedToItsMetadata()
    {
        var storage = StoreWith(Payload);

        var (metadata, read) = await OpenAsync(Reader(storage), StoredScene());

        read.Status.Should().Be(SceneObjectAssetReadStatus.Found);
        metadata.FromObjectStorage.Should().BeTrue();
        (await ReadAllAsync(read)).Should().Equal(Payload);
        storage.MetadataReads.Should().Equal($"{Prefix}/{Tile}");
        storage.ContentReads.Should().Equal(new PinnedSceneObjectStore.ObjectRead($"{Prefix}/{Tile}", 0, Payload.Length));
        Directory.Exists(_localRoot).Should().BeFalse("a replica must not write scene files to serve one tile");
    }

    [UnitTest]
    public async Task OpenReadAsync_Range_RequestsOnlyThoseBytes()
    {
        var storage = StoreWith(Payload);

        var (_, read) = await OpenAsync(Reader(storage), StoredScene(), new SceneByteRange(100, 64));

        (read.RangeStart, read.RangeEnd).Should().Be((100, 163));
        (await ReadAllAsync(read)).Should().Equal(Payload[100..164]);
        storage.ContentReads.Should().Equal(new PinnedSceneObjectStore.ObjectRead($"{Prefix}/{Tile}", 100, 64));
    }

    [UnitTest]
    public async Task OpenReadAsync_RangePastTheEnd_IsClampedWithoutOverflow()
    {
        var storage = StoreWith(Payload);

        var (_, read) = await OpenAsync(Reader(storage), StoredScene(), new SceneByteRange(1000, long.MaxValue));

        (await ReadAllAsync(read)).Should().Equal(Payload[1000..]);
    }

    [UnitTest]
    public async Task OpenReadAsync_LocalStorageProviderRange_SeeksThePinnedDownload()
    {
        var storage = StoreWith(Payload, CloudStorageProvider.Local);

        var (_, read) = await OpenAsync(Reader(storage), StoredScene(), new SceneByteRange(10, 5));

        (await ReadAllAsync(read)).Should().Equal(Payload[10..15]);
    }

    [UnitTheory]
    [InlineData(100, SceneObjectAssetReadStatus.Found)]
    [InlineData(300, SceneObjectAssetReadStatus.ByteBudgetExceeded)]
    public async Task OpenReadAsync_NoRangeReaderAndDownloadCannotSeek_ReadsThroughOnlyUpToTheCeiling(
        long start, SceneObjectAssetReadStatus expected)
    {
        var storage = StoreWith(Payload, CloudStorageProvider.Local);
        storage.DownloadsCannotSeek = true;
        var reader = Reader(storage, new SceneObjectOriginOptions { MaxRangeReadBytes = 256 });

        var (_, read) = await OpenAsync(reader, StoredScene(), new SceneByteRange(start, 8));

        read.Status.Should().Be(expected);
        if (expected is SceneObjectAssetReadStatus.Found)
        {
            (await ReadAllAsync(read)).Should().Equal(Payload[(int)start..((int)start + 8)]);
        }

        storage.OpenContentStreams.Should().Be(0, "a refused or fully read download is released");
    }

    [UnitTest]
    public async Task OpenReadAsync_DownloadSeekFails_ReleasesTheDownload()
    {
        var storage = StoreWith(Payload, CloudStorageProvider.Local);
        storage.SeekFailure = new IOException("seek failed");

        var act = () => OpenAsync(Reader(storage), StoredScene(), new SceneByteRange(10, 5));

        await act.Should().ThrowAsync<IOException>();
        storage.OpenContentStreams.Should().Be(0);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenReadAsync_ObjectReplacedAfterMetadata_ReportsRevisionChanged(bool ranged)
    {
        var storage = StoreWith(Payload);
        storage.AfterMetadataRead = key => storage.Put(key, [1, 2, 3]);

        var (_, read) = await OpenAsync(Reader(storage), StoredScene(), ranged ? new SceneByteRange(0, 8) : null);

        read.Status.Should().Be(SceneObjectAssetReadStatus.RevisionChanged);
        read.Content.Should().BeNull();
    }

    [UnitTest]
    public async Task OpenReadAsync_ProviderReturnsNoETag_FailsClosed()
    {
        var storage = StoreWith(Payload);
        storage.OmitETags = true;

        var (_, read) = await OpenAsync(Reader(storage), StoredScene());

        read.Status.Should().Be(SceneObjectAssetReadStatus.RevisionChanged);
        storage.ContentReads.Should().BeEmpty();
    }

    [UnitTest]
    public async Task GetMetadataAsync_RemoteStoreAndStaleLocalFile_IgnoresTheLocalFile()
    {
        await WriteLocalTileAsync([9, 9]);
        var storage = StoreWith(Payload);

        var metadata = await Reader(storage).GetMetadataAsync(StoredScene(), Tile);

        metadata!.FromObjectStorage.Should().BeTrue();
        metadata.ContentLength.Should().Be(Payload.Length);
    }

    [UnitTest]
    public async Task IsObjectStoreAuthoritative_OnlyForPublishedScenesOnARemoteStore()
    {
        Reader(StoreWith(Payload)).IsObjectStoreAuthoritative(StoredScene()).Should().BeTrue();
        Reader(StoreWith(Payload, CloudStorageProvider.AzureBlob)).IsObjectStoreAuthoritative(StoredScene()).Should().BeTrue();
        Reader(StoreWith(Payload, CloudStorageProvider.Local)).IsObjectStoreAuthoritative(StoredScene()).Should().BeFalse();
        Reader(StoreWith(Payload)).IsObjectStoreAuthoritative(StoredScene() with { AssetStoragePrefix = null }).Should().BeFalse();
        Reader(storage: null).IsObjectStoreAuthoritative(StoredScene()).Should().BeFalse();
        (await Reader(storage: null).GetMetadataAsync(StoredScene(), Tile)).Should().BeNull();
    }

    [UnitTest]
    public async Task OpenReadAsync_LocalRange_StreamsExactSlice()
    {
        await WriteLocalTileAsync(Payload);

        var (metadata, read) = await OpenAsync(Reader(storage: null), LocalScene(), new SceneByteRange(32, 48));

        metadata.FromObjectStorage.Should().BeFalse();
        (await ReadAllAsync(read)).Should().Equal(Payload[32..80]);
    }

    [UnitTest]
    public async Task OpenReadAsync_LocalFileReplacedAfterMetadata_ReportsRevisionChanged()
    {
        await WriteLocalTileAsync(Payload);
        var reader = Reader(storage: null);
        var metadata = await reader.GetMetadataAsync(LocalScene(), Tile);
        await WriteLocalTileAsync([1, 2, 3]);

        await using var read = await reader.OpenReadAsync(LocalScene(), metadata!);

        read.Status.Should().Be(SceneObjectAssetReadStatus.RevisionChanged);
    }

    [UnitTheory]
    [InlineData("../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData("tiles/../../secret")]
    [InlineData("%2e%2e/secret")]
    [InlineData(SceneAssetHydration.ManifestObjectName)]
    [InlineData(SceneAssetHydration.MarkerFileName)]
    public async Task OpenReadAsync_UnsafeOrInternalPath_IsRejectedBeforeStorage(string path)
    {
        var storage = StoreWith(Payload);
        storage.Put($"{Prefix}/{path}", Payload);
        var reader = Reader(storage);
        var forged = (await reader.GetMetadataAsync(StoredScene(), Tile))! with { RelativePath = path };
        storage.MetadataReads.Clear();

        (await reader.GetMetadataAsync(StoredScene(), path)).Should().BeNull();
        await using var read = await reader.OpenReadAsync(StoredScene(), forged);

        read.Status.Should().Be(SceneObjectAssetReadStatus.InvalidPath);
        storage.MetadataReads.Should().BeEmpty();
        storage.ContentReads.Should().BeEmpty();
    }

    [UnitTest]
    public async Task OpenReadAsync_OverlongOrOutOfBoundsRange_IsRefusedBeforeReadingContent()
    {
        var storage = StoreWith(Payload);
        var reader = Reader(storage, new SceneObjectOriginOptions { MaxRangeReadBytes = 256 });

        (await OpenAsync(reader, StoredScene(), new SceneByteRange(0, 300))).Read.Status
            .Should().Be(SceneObjectAssetReadStatus.ByteBudgetExceeded);
        (await OpenAsync(reader, StoredScene(), new SceneByteRange(5000, 10))).Read.Status
            .Should().Be(SceneObjectAssetReadStatus.RangeUnsatisfiable);
        storage.ContentReads.Should().BeEmpty();
    }

    private static PinnedSceneObjectStore StoreWith(byte[] bytes, CloudStorageProvider provider = CloudStorageProvider.AwsS3)
    {
        var storage = new PinnedSceneObjectStore(provider);
        storage.Put($"{Prefix}/{Tile}", bytes);
        return storage;
    }

    private static SceneObjectOriginReader Reader(PinnedSceneObjectStore? storage, SceneObjectOriginOptions? options = null)
        => new(
            Options.Create(options ?? new SceneObjectOriginOptions()),
            NullLogger<SceneObjectOriginReader>.Instance,
            storage,
            storage is null ? null : [storage],
            Options.Create(new CloudStorageOptions
            {
                AwsS3 = new AwsS3Options { BucketName = PinnedSceneObjectStore.Bucket },
            }));

    private SceneDataset LocalScene() => new() { Id = "city", Name = "City", AssetRoot = _localRoot };

    private SceneDataset StoredScene() => LocalScene() with { AssetStoragePrefix = Prefix };

    private async Task WriteLocalTileAsync(byte[] bytes)
    {
        var path = Path.Join(_localRoot, Tile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes);
    }

    private static async Task<(SceneObjectAssetMetadata Metadata, SceneObjectAssetReadResult Read)> OpenAsync(
        SceneObjectOriginReader reader,
        SceneDataset scene,
        SceneByteRange? range = null)
    {
        var metadata = await reader.GetMetadataAsync(scene, Tile);
        metadata.Should().NotBeNull();
        return (metadata!, await reader.OpenReadAsync(scene, metadata!, range));
    }

    private static async Task<byte[]> ReadAllAsync(SceneObjectAssetReadResult read)
    {
        await using var content = read.Content!;
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
