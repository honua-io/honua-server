// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Aws.UnitTests.Source.Features.FileStorage;

public sealed class AwsS3RangeReaderTests
{
    [UnitTest]
    public async Task ReadRangeAsync_NegativeOffset_ThrowsArgumentOutOfRangeException()
    {
        using var client = new StubS3Client();
        var reader = new AwsS3RangeReader(client);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reader.ReadRangeAsync("bucket", "key", offset: -1, length: 10));
    }

    [UnitTest]
    public async Task ReadRangeAsync_ZeroOrNegativeLength_ThrowsArgumentOutOfRangeException()
    {
        using var client = new StubS3Client();
        var reader = new AwsS3RangeReader(client);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reader.ReadRangeAsync("bucket", "key", offset: 0, length: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reader.ReadRangeAsync("bucket", "key", offset: 0, length: -5));
    }

    [UnitTest]
    public async Task ReadRangeAsync_OffsetOverflow_ThrowsArgumentOutOfRangeException()
    {
        using var client = new StubS3Client();
        var reader = new AwsS3RangeReader(client);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reader.ReadRangeAsync("bucket", "key", offset: long.MaxValue - 2, length: 10));
    }

    [UnitTest]
    public async Task ReadRangeStreamAsync_InvalidRange_ThrowsArgumentOutOfRangeException()
    {
        using var client = new StubS3Client();
        var reader = new AwsS3RangeReader(client);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reader.ReadRangeStreamAsync("bucket", "key", offset: 0, length: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reader.ReadRangeStreamAsync("bucket", "key", offset: long.MaxValue - 1, length: 5));
    }

    [UnitTest]
    public async Task ReadRangeAsync_OversizedResponse_ThrowsInvalidDataException()
    {
        using var client = new StubS3Client { ResponseBytes = new byte[12] };
        var reader = new AwsS3RangeReader(client);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => reader.ReadRangeAsync("bucket", "key", offset: 0, length: 8));
    }

    [UnitTest]
    public async Task ReadRangeStreamAsync_OversizedResponse_ThrowsInvalidDataException()
    {
        using var client = new StubS3Client { ResponseBytes = new byte[12] };
        var reader = new AwsS3RangeReader(client);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => reader.ReadRangeStreamAsync("bucket", "key", offset: 0, length: 8));
    }

    [UnitTest]
    public async Task ReadRangeStreamAsync_SmallPayloadWithLargeCeiling_ReturnsActualBytesWithoutOverAllocating()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        using var client = new StubS3Client { ResponseBytes = payload };
        var reader = new AwsS3RangeReader(client);

        using var stream = await reader.ReadRangeStreamAsync("bucket", "key", offset: 0, length: 64 * 1024 * 1024);
        var memory = Assert.IsType<MemoryStream>(stream);

        Assert.Equal(payload, memory.ToArray());
        Assert.True(memory.Capacity < 1024 * 1024, $"Expected small capacity, got {memory.Capacity}.");
    }

    [UnitTest]
    public async Task GetObjectMetadataAsync_NonSha256Base64Digest_ReturnsNullChecksum()
    {
        using var client = new StubS3Client
        {
            ChecksumSha256 = Convert.ToBase64String(new byte[16])
        };
        var reader = new AwsS3RangeReader(client);

        var metadata = await reader.GetObjectMetadataAsync("bucket", "key");

        Assert.Null(metadata.ChecksumAlgorithm);
        Assert.Null(metadata.ChecksumValue);
    }

    [UnitTest]
    public async Task GetObjectMetadataAsync_ValidSha256Base64Digest_ReturnsHexChecksum()
    {
        var digest = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        using var client = new StubS3Client
        {
            ChecksumSha256 = Convert.ToBase64String(digest)
        };
        var reader = new AwsS3RangeReader(client);

        var metadata = await reader.GetObjectMetadataAsync("bucket", "key");

        Assert.Equal("sha256", metadata.ChecksumAlgorithm);
        Assert.Equal(Convert.ToHexString(digest), metadata.ChecksumValue);
    }

    [UnitTest]
    public async Task ListFilesAsync_NonPositiveMaxResults_ReturnsEmptyWithoutListing()
    {
        using var client = new StubS3Client();
        var options = Options.Create(new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options { BucketName = "bucket", Region = "us-east-1" }
        });
        var storage = new AwsS3FileStorage(
            options,
            NullLogger<AwsS3FileStorage>.Instance,
            new NoOpUploadProgressStore(),
            client);

        var zero = await storage.ListFilesAsync(maxResults: 0);
        var negative = await storage.ListFilesAsync(maxResults: -3);

        Assert.Empty(zero);
        Assert.Empty(negative);
        Assert.Equal(0, client.ListCalls);
    }

    private sealed class StubS3Client() : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public byte[] ResponseBytes { get; init; } = [];
        public string? ChecksumSha256 { get; init; }
        public int ListCalls { get; private set; }

        public override Task<GetObjectResponse> GetObjectAsync(
            GetObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            var response = new GetObjectResponse { ResponseStream = new MemoryStream(ResponseBytes) };
            response.Headers.ContentLength = ResponseBytes.Length;
            return Task.FromResult(response);
        }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
        {
            var response = new GetObjectMetadataResponse
            {
                ChecksumSHA256 = ChecksumSha256,
                ETag = "\"etag\""
            };
            response.Headers.ContentLength = 10;
            return Task.FromResult(response);
        }

        public override Task<ListObjectsV2Response> ListObjectsV2Async(
            ListObjectsV2Request request,
            CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return Task.FromResult(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "a.txt", Size = 1 }]
            });
        }
    }

    private sealed class NoOpUploadProgressStore : Honua.Core.Features.Infrastructure.Abstractions.IUploadProgressStore
    {
        public Task<UploadProgress?> GetProgressAsync(string uploadId, CancellationToken cancellationToken = default)
            => Task.FromResult<UploadProgress?>(null);

        public Task SetProgressAsync(string uploadId, UploadProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteProgressAsync(string uploadId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetActiveUploadIdsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<UploadProgress>>([]);
    }
}
