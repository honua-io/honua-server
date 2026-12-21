// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.TestKit.Attributes;
using static Honua.Tests.Shared.StagedUploadAssertions;

namespace Honua.Server.Tests.Features.StagedUploads;

// What every storage provider must do. A new provider derives from this class instead of writing its own version.
public abstract class StagedContentStoreContractTests
{
    private readonly Guid _sessionId = Guid.NewGuid();

    protected abstract IStagedContentStore Store { get; }

    [UnitTest]
    public async Task WritePart_RepeatedAttempts_GetDifferentKeysAndTheRealDigest()
    {
        var first = await WritePartAsync(1, "abcd"u8.ToArray());
        var second = await WritePartAsync(1, "abcx"u8.ToArray());

        second.StorageKey.Should().NotBe(first.StorageKey);
        first.Sha256.Should().Equal(SHA256.HashData("abcd"u8));
        first.SizeBytes.Should().Be(4);
        (await ReadAsync(first.StorageKey)).Should().Equal("abcd"u8.ToArray(), "a later attempt never changes an earlier one");
    }

    [UnitTest]
    public async Task WritePart_WrongLength_IsASizeMismatch()
    {
        await ShouldFailAsync(() => WritePartAsync(1, "abc"u8.ToArray(), declaredBytes: 4), StagedUploadFailure.SizeMismatch);
        await ShouldFailAsync(() => WritePartAsync(1, "abcde"u8.ToArray(), declaredBytes: 4), StagedUploadFailure.SizeMismatch);
    }

    [UnitTest]
    public async Task Assemble_PartsInOrder_JoinsThemWithTheWholeDigest()
    {
        var second = await WritePartAsync(2, "ef"u8.ToArray());
        var first = await WritePartAsync(1, "abcd"u8.ToArray());

        var joined = await Store.AssembleAsync(_sessionId, [ToPart(1, first), ToPart(2, second)]);

        joined.SizeBytes.Should().Be(6);
        joined.Sha256.Should().Equal(SHA256.HashData("abcdef"u8));
        (await ReadAsync(joined.StorageKey)).Should().Equal("abcdef"u8.ToArray());
    }

    [UnitTest]
    public async Task Assemble_MissingPart_IsContentLost()
    {
        var part = await WritePartAsync(1, "abcd"u8.ToArray());
        await Store.DeleteAsync(_sessionId, part.StorageKey);

        await ShouldFailAsync(() => Store.AssembleAsync(_sessionId, [ToPart(1, part)]), StagedUploadFailure.ContentLost);
    }

    [UnitTest]
    public async Task Delete_RepeatedOrUnknown_Succeeds()
    {
        var part = await WritePartAsync(1, "abcd"u8.ToArray());

        await Store.DeleteAsync(_sessionId, part.StorageKey);
        await Store.DeleteAsync(_sessionId, part.StorageKey);
        await Store.DeleteAllAsync(_sessionId);
        await Store.DeleteAllAsync(_sessionId);
        await Store.DeleteAllExceptAsync(Guid.NewGuid(), part.StorageKey);

        await ShouldFailAsync(() => ReadAsync(part.StorageKey), StagedUploadFailure.ContentLost);
    }

    [UnitTest]
    public async Task DeleteAllExcept_PublishedContent_KeepsOnlyThat()
    {
        var part = await WritePartAsync(1, "abcd"u8.ToArray());
        var content = await Store.AssembleAsync(_sessionId, [ToPart(1, part)]);

        await Store.DeleteAllExceptAsync(_sessionId, content.StorageKey);

        (await ReadAsync(content.StorageKey)).Should().Equal("abcd"u8.ToArray());
        await ShouldFailAsync(() => ReadAsync(part.StorageKey), StagedUploadFailure.ContentLost);
    }

    [UnitTest]
    public async Task OpenRead_ContentNeverWrittenInThisSession_IsContentLost()
    {
        var part = await WritePartAsync(1, "abcd"u8.ToArray());

        await ShouldFailAsync(() => Store.OpenReadAsync(Guid.NewGuid(), part.StorageKey), StagedUploadFailure.ContentLost);
    }

    protected Task<StagedContentWrite> WritePartAsync(int number, byte[] content, long? declaredBytes = null)
        => Store.WritePartAsync(_sessionId, new StagedPartContent(number, declaredBytes ?? content.Length, new MemoryStream(content)));

    private static StagedUploadPart ToPart(int number, StagedContentWrite write)
        => new() { Number = number, SizeBytes = write.SizeBytes, Sha256 = write.Sha256, StorageKey = write.StorageKey };

    private async Task<byte[]> ReadAsync(string storageKey)
    {
        await using var stream = await Store.OpenReadAsync(_sessionId, storageKey);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }
}
