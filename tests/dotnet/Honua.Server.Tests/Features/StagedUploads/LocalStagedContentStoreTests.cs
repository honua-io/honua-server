// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;
using Microsoft.Extensions.Options;
using static Honua.Tests.Shared.StagedUploadAssertions;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Unit")]
public sealed class LocalStagedContentStoreTests : StagedContentStoreContractTests, IDisposable
{
    private const int DiskFullErrno = 28;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("honua-staged-store-");
    private readonly RecordingLogger<LocalStagedContentStore> _logger = new();

    public LocalStagedContentStoreTests()
        => Store = new LocalStagedContentStore(Options.Create(new LocalStorageOptions { BasePath = _root.FullName }), _logger);

    protected override IStagedContentStore Store { get; }

    public void Dispose() => _root.Delete(recursive: true);

    [UnitTest]
    public async Task WritePart_FailedSource_LeavesNoFileBehind()
    {
        await ShouldFailAsync(() => WritePartAsync(1, "abc"u8.ToArray(), declaredBytes: 4), StagedUploadFailure.SizeMismatch);

        _root.EnumerateFiles("*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [UnitTest]
    public async Task WritePart_OnUnix_IsReadableByTheOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await WritePartAsync(1, "abcd"u8.ToArray());

        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
        var file = _root.EnumerateFiles("part-*", SearchOption.AllDirectories).Single();
        (file.UnixFileMode & others).Should().Be(UnixFileMode.None);
        (file.Directory!.UnixFileMode & others).Should().Be(UnixFileMode.None);
    }

    [UnitTest]
    public async Task Assemble_VolumeWithoutRoomForTheJoinedFile_IsInsufficientStorageAndWritesNothing()
    {
        var full = new LocalStagedContentStore(
            Options.Create(new LocalStorageOptions { BasePath = _root.FullName }), _logger, availableBytes: _ => 5);
        var sessionId = Guid.NewGuid();
        var first = await full.WritePartAsync(sessionId, new StagedPartContent(1, 4, new MemoryStream("abcd"u8.ToArray())));
        var second = await full.WritePartAsync(sessionId, new StagedPartContent(2, 2, new MemoryStream("ef"u8.ToArray())));

        await ShouldFailAsync(
            () => full.AssembleAsync(sessionId, [ToPart(1, first), ToPart(2, second)]), StagedUploadFailure.InsufficientStorage);

        _root.EnumerateFiles("content.*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [UnitTest]
    public async Task WritePart_VolumeFull_IsInsufficientStorage()
    {
        var full = new FailingStream(new IOException("No space left on device", DiskFullErrno));

        await ShouldFailAsync(
            () => Store.WritePartAsync(Guid.NewGuid(), new StagedPartContent(1, 4, full)), StagedUploadFailure.InsufficientStorage);
    }

    [UnitTest]
    public async Task ListSessionsUnchangedFor_OnlyOldSessionFolders_AreListed()
    {
        var old = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        await WriteToAsync(old);
        await WriteToAsync(fresh);
        var stranger = Directory.CreateDirectory(Path.Join(_root.FullName, "staged-uploads", "not-a-session"));
        foreach (var stale in new[] { Path.Join(_root.FullName, "staged-uploads", old.ToString("N")), stranger.FullName })
        {
            Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-30));
        }

        var listed = await ((IStagedContentInventory)Store).ListSessionsUnchangedForAsync(TimeSpan.FromDays(7));

        listed.Should().Equal(old);
    }

    [UnitTest]
    public async Task StorageFailure_NeverExposesTheLocalPath()
    {
        var failure = await Assert.ThrowsAsync<StagedUploadException>(() => Store.OpenReadAsync(Guid.NewGuid(), "content.missing"));

        failure.ToString().Should().NotContain(_root.FullName);
        _logger.Messages.Should().ContainSingle().Which.Should().NotContain(_root.Name);
    }

    [UnitTest]
    public async Task StorageKey_ThatEscapesTheSession_IsRefused()
    {
        foreach (var key in new[] { "../other/content", "/etc/hostname", "..", string.Empty })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Store.OpenReadAsync(Guid.NewGuid(), key));
        }
    }

    private Task<StagedContentWrite> WriteToAsync(Guid sessionId)
        => Store.WritePartAsync(sessionId, new StagedPartContent(1, 4, new MemoryStream("abcd"u8.ToArray())));

    private static StagedUploadPart ToPart(int number, StagedContentWrite write)
        => new() { Number = number, SizeBytes = write.SizeBytes, Sha256 = write.Sha256, StorageKey = write.StorageKey };

    private sealed class FailingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(failure);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
