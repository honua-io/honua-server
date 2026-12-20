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
        var storage = Substitute.For<ICloudFileStorage>();
        byte[]? stored = null;
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.Arg<FileUploadRequest>();
            request.ObjectKeyOverride.Should().Be("audit-chain/head.json");
            using var copy = new MemoryStream();
            request.Content.CopyTo(copy);
            stored = copy.ToArray();
            return new UploadResult { Success = true };
        });
        storage.DownloadBytesAsync("audit-chain/head.json", Arg.Any<CancellationToken>()).Returns(_ => stored);
        var store = new StorageAuditChainAnchorStore(storage, "/audit-chain/");
        var anchor = AuditChainAnchor.Sign(Key, new AuditChainHead(3, 7, new string('e', 64)), DateTimeOffset.UtcNow);

        await store.WriteAsync(anchor);
        var read = await store.ReadAsync();

        read.Should().Be(anchor);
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
}
