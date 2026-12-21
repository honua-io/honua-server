// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Server.Features.Infrastructure.AuditLog;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.HealthCheck;

public sealed class StorageAuditChainAnchorStoreTests
{
    private static readonly byte[] Key = Enumerable.Repeat((byte)0x21, 32).ToArray();

    [UnitTest]
    public async Task WriteThenRead_RoundTripsTheSignedHead_UnderTheConfiguredFolder()
    {
        var objects = new ConditionalObjects();
        var store = new StorageAuditChainAnchorStore(objects.Storage, "/audit-chain/");
        var anchor = Anchor(sequence: 3, auditId: 7);

        (await store.WriteAsync(anchor)).Should().BeTrue();
        var read = await store.ReadAsync();

        read.Should().Be(anchor);
        objects.Keys.Should().Equal("audit-chain/head.json");
    }

    [UnitTest]
    public async Task Write_StoredHeadFurtherAlong_KeepsTheStoredHead()
    {
        var objects = new ConditionalObjects();
        var store = new StorageAuditChainAnchorStore(objects.Storage, "audit-chain");
        var newer = Anchor(sequence: 9, auditId: 12);
        await store.WriteAsync(newer);

        (await store.WriteAsync(Anchor(sequence: 8, auditId: 11))).Should().BeFalse();

        (await store.ReadAsync()).Should().Be(newer);
    }

    [UnitTest]
    public async Task Write_HeadPublishedMeanwhileByAnotherServer_IsNotOverwritten()
    {
        var objects = new ConditionalObjects();
        var store = new StorageAuditChainAnchorStore(objects.Storage, "audit-chain");
        await store.WriteAsync(Anchor(sequence: 4, auditId: 4));
        var newer = Anchor(sequence: 6, auditId: 6);
        objects.BeforeNextUpload = () => objects.Put("audit-chain/head.json", newer.ToJsonUtf8());

        (await store.WriteAsync(Anchor(sequence: 5, auditId: 5))).Should().BeFalse();

        (await store.ReadAsync()).Should().Be(newer);
    }

    [UnitTest]
    public async Task Read_WhenNothingPublished_ReturnsNull()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.DownloadBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((byte[]?)null);

        (await new StorageAuditChainAnchorStore(storage, "audit-chain").ReadAsync()).Should().BeNull();
    }

    [UnitTest]
    public async Task Read_WhenThePublishedObjectIsNotAnAnchor_FailsClosed()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.DownloadBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}"u8.ToArray());

        var read = () => new StorageAuditChainAnchorStore(storage, "audit-chain").ReadAsync();

        await read.Should().ThrowAsync<InvalidDataException>();
    }

    private static AuditChainAnchor Anchor(long sequence, long auditId)
        => AuditChainAnchor.Sign(Key, new AuditChainHead(sequence, auditId, new string('e', 64)), DateTimeOffset.UtcNow);

    // An object store whose conditional reads and writes compare ETags the way S3 and Azure Blob do.
    private sealed class ConditionalObjects
    {
        private readonly Dictionary<string, (byte[] Content, string ETag)> _objects = new(StringComparer.Ordinal);
        private int _revision;

        public ConditionalObjects()
        {
            Storage = Substitute.For<ICloudFileStorage>();
            Storage.DownloadBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => _objects.TryGetValue(call.Arg<string>(), out var stored) ? stored.Content : null);
            Storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => _objects.TryGetValue(call.Arg<string>(), out var stored)
                    ? new CloudFile { FileId = call.Arg<string>(), FileName = "head.json", StoragePath = call.Arg<string>(), ContentType = "application/json", SizeBytes = stored.Content.Length, UploadedAt = DateTimeOffset.UtcNow, ETag = stored.ETag, Provider = CloudStorageProvider.AwsS3 }
                    : null);
            Storage.DownloadIfMatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => DownloadIfMatch(call.ArgAt<string>(0), call.ArgAt<string>(1)));
            Storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => UploadIfMatch(call.Arg<FileUploadRequest>(), call.ArgAt<string?>(1)));
        }

        private MemoryStream? DownloadIfMatch(string key, string expectedETag)
        {
            if (!_objects.TryGetValue(key, out var stored))
            {
                return null;
            }

            return stored.ETag == expectedETag
                ? new MemoryStream(stored.Content)
                : throw new CloudFileRevisionChangedException();
        }

        private UploadResult UploadIfMatch(FileUploadRequest request, string? expectedETag)
        {
            var interleaved = BeforeNextUpload;
            BeforeNextUpload = null;
            interleaved?.Invoke();
            var key = request.ObjectKeyOverride!;
            var current = _objects.TryGetValue(key, out var stored) ? stored.ETag : null;
            if (current != expectedETag)
            {
                return UploadResult.CreateFailure("precondition failed");
            }

            using var copy = new MemoryStream();
            request.Content.CopyTo(copy);
            Put(key, copy.ToArray());
            return new UploadResult { Success = true };
        }

        public ICloudFileStorage Storage { get; }

        public Action? BeforeNextUpload { get; set; }

        public IEnumerable<string> Keys => _objects.Keys;

        public void Put(string key, byte[] content)
            => _objects[key] = (content, "\"etag-" + (++_revision).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"");
    }
}
