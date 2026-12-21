// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.FileStorage;
using Honua.Server.Tests.Features.StagedUploads;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Honua.Tests.Shared.StagedUploadAssertions;

namespace Honua.CloudIntegration.Tests;

// The S3 provider against LocalStack: the shared provider contract plus the S3 paths the contract cannot
// reach. The inherited contract cells cannot skip, so this class needs Docker to pass.
[Trait(CloudIntegrationTraits.Category, CloudIntegrationTraits.CloudIntegration)]
public sealed class AwsS3StagedContentStoreLocalStackTests
    : StagedContentStoreContractTests, IClassFixture<LocalStackFixture>, IAsyncLifetime, IDisposable
{
    private const string Bucket = "staged-uploads-contract";
    private const int Mebibyte = 1024 * 1024;
    private const string NeedsLocalStack = "LocalStack is not available (Docker daemon absent).";

    private readonly LocalStackFixture _localStack;
    private readonly AwsS3Options _options;
    private readonly AmazonS3Client _client;
    private readonly AwsS3StagedContentStore _store;
    private readonly Guid _sessionId = Guid.NewGuid();

    public AwsS3StagedContentStoreLocalStackTests(LocalStackFixture localStack)
    {
        _localStack = localStack;
        _options = new AwsS3Options
        {
            BucketName = Bucket,
            Region = LocalStackFixture.Region,
            ServiceUrl = localStack.ServiceUrl,
            ForcePathStyle = true,
            AccessKeyId = LocalStackFixture.AccessKeyId,
            SecretAccessKey = LocalStackFixture.SecretAccessKey,
            KeyPrefix = $"contract-{Guid.NewGuid():N}",
        };
        _client = AwsS3FileStorage.CreateClient(_options);
        _store = new AwsS3StagedContentStore(
            Options.Create(new CloudStorageOptions { Provider = CloudStorageProvider.AwsS3, AwsS3 = _options }),
            Options.Create(new StagedUploadOptions()),
            NullLogger<AwsS3StagedContentStore>.Instance);
    }

    protected override IStagedContentStore Store
        => _localStack.Available ? _store : throw new InvalidOperationException(NeedsLocalStack);

    private string SessionPrefix => $"{_options.KeyPrefix}/staged-uploads/{_sessionId:N}/";

    public async Task InitializeAsync()
    {
        if (_localStack.Available && !await AmazonS3Util.DoesS3BucketExistV2Async(_client, Bucket))
        {
            await _client.PutBucketAsync(new PutBucketRequest { BucketName = Bucket });
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _client.Dispose();

    [SkippableFact]
    public async Task WritePart_ForwardOnlyBody_StreamsWithItsDeclaredLength()
    {
        Skip.IfNot(_localStack.Available, NeedsLocalStack);
        var content = RandomNumberGenerator.GetBytes(300_000);
        await using var body = ForwardOnly(content);

        var written = await _store.WritePartAsync(_sessionId, new StagedPartContent(1, content.Length, body));

        written.Sha256.Should().Equal(SHA256.HashData(content));
        (await ReadAsync(written.StorageKey)).Should().Equal(content);
    }

    [SkippableFact]
    public async Task Assemble_LargerThanOneS3Part_UsesMultipartAndKeepsTheWholeDigest()
    {
        Skip.IfNot(_localStack.Available, NeedsLocalStack);
        var contents = new[] { 7 * Mebibyte, 7 * Mebibyte, 6 * Mebibyte }.Select(RandomNumberGenerator.GetBytes).ToArray();
        var parts = await WritePartsAsync(contents);
        var whole = contents.SelectMany(part => part).ToArray();

        var joined = await _store.AssembleAsync(_sessionId, parts);

        joined.Sha256.Should().Equal(SHA256.HashData(whole));
        S3StagedObjectKey.Parse(joined.StorageKey).ETag.Should().EndWith("-2", "20 MiB is sent as two 16 MiB-aligned S3 parts");
        (await ReadAsync(joined.StorageKey)).Should().Equal(whole);
        (await OpenUploadsAsync()).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task DeleteAll_AfterACrashedAssembly_LeavesNoObjectsOrUploads()
    {
        Skip.IfNot(_localStack.Available, NeedsLocalStack);
        await WritePartsAsync("abcd"u8.ToArray());
        await _client.InitiateMultipartUploadAsync(Bucket, SessionPrefix + S3StagedObjectKey.NewName("content"));

        await _store.DeleteAllAsync(_sessionId);

        (await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, Prefix = SessionPrefix })).S3Objects
            .Should().BeNullOrEmpty();
        (await OpenUploadsAsync()).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task OpenRead_ObjectOverwrittenOutOfBand_FailsInsteadOfReturningOtherBytes()
    {
        Skip.IfNot(_localStack.Available, NeedsLocalStack);
        var parts = await WritePartsAsync("abcd"u8.ToArray());
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = Bucket,
            Key = SessionPrefix + S3StagedObjectKey.Parse(parts[0].StorageKey).Name,
            ContentBody = "evil",
        });

        await ShouldFailAsync(() => ReadAsync(parts[0].StorageKey), StagedUploadFailure.ContentLost);
        await ShouldFailAsync(() => _store.AssembleAsync(_sessionId, parts), StagedUploadFailure.ContentLost);
    }

    private static DeflateStream ForwardOnly(byte[] content)
    {
        var compressed = new MemoryStream();
        using (var deflate = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(content);
        }

        compressed.Position = 0;
        return new DeflateStream(compressed, CompressionMode.Decompress);
    }

    private async Task<List<StagedUploadPart>> WritePartsAsync(params byte[][] contents)
    {
        var parts = new List<StagedUploadPart>();
        for (var index = 0; index < contents.Length; index++)
        {
            var written = await _store.WritePartAsync(
                _sessionId, new StagedPartContent(index + 1, contents[index].Length, new MemoryStream(contents[index])));
            parts.Add(new StagedUploadPart { Number = index + 1, SizeBytes = written.SizeBytes, Sha256 = written.Sha256, StorageKey = written.StorageKey });
        }

        return parts;
    }

    private async Task<byte[]> ReadAsync(string storageKey)
    {
        await using var stream = await _store.OpenReadAsync(_sessionId, storageKey);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private async Task<List<MultipartUpload>> OpenUploadsAsync()
        => (await _client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket, Prefix = SessionPrefix }))
            .MultipartUploads ?? [];
}
