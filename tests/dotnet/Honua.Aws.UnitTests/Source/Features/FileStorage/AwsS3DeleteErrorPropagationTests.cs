// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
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

public sealed class AwsS3DeleteErrorPropagationTests
{
    [UnitTest]
    public async Task DeleteAsync_WhenDeleteThrowsServerError_PropagatesException()
    {
        using var client = new FaultingDeleteS3Client(
            _ => throw new AmazonS3Exception("boom") { StatusCode = HttpStatusCode.InternalServerError });
        var storage = CreateStorage(client);

        var ex = await Assert.ThrowsAsync<AmazonS3Exception>(() => storage.DeleteAsync("attachments/1.bin"));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [UnitTest]
    public async Task DeleteAsync_WhenDeleteThrowsIoException_PropagatesException()
    {
        using var client = new FaultingDeleteS3Client(
            _ => throw new IOException("connection reset"));
        var storage = CreateStorage(client);

        await Assert.ThrowsAsync<IOException>(() => storage.DeleteAsync("attachments/1.bin"));
    }

    [UnitTest]
    public async Task DeleteAsync_WhenDeleteReturnsNotFound_ReturnsFalse()
    {
        using var client = new FaultingDeleteS3Client(
            _ => throw new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });
        var storage = CreateStorage(client);

        Assert.False(await storage.DeleteAsync("attachments/1.bin"));
    }

    [UnitTest]
    public async Task DeleteBatchAsync_WhenOneDeleteFails_ContinuesDeletingRemainingObjects()
    {
        var deleted = new List<string>();
        using var client = new FaultingDeleteS3Client(request =>
        {
            if (request.Key.EndsWith("fail.bin", StringComparison.Ordinal))
            {
                throw new AmazonS3Exception("transient") { StatusCode = HttpStatusCode.ServiceUnavailable };
            }

            deleted.Add(request.Key);
            return new DeleteObjectResponse();
        })
        {
            ListedKeys = ["batch-1/fail.bin", "batch-1/ok.bin"],
        };
        var storage = CreateStorage(client);

        var count = await storage.DeleteBatchAsync("batch-1");

        Assert.Equal(1, count);
        Assert.Equal(["batch-1/ok.bin"], deleted);
    }

    private static AwsS3FileStorage CreateStorage(IAmazonS3 client)
    {
        var options = new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options { BucketName = "bucket", Region = "us-east-1" },
        };
        return new AwsS3FileStorage(
            Options.Create(options),
            NullLogger<AwsS3FileStorage>.Instance,
            new StagedOutputS3UploadTests.DiscardedUploadProgress(),
            client);
    }

    private sealed class FaultingDeleteS3Client(Func<DeleteObjectRequest, DeleteObjectResponse> onDelete)
        : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public IReadOnlyList<string> ListedKeys { get; init; } = [];

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GetObjectMetadataResponse { ETag = "\"etag\"" });

        public override Task<DeleteObjectResponse> DeleteObjectAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
            => DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucketName, Key = key }, cancellationToken);

        public override Task<DeleteObjectResponse> DeleteObjectAsync(
            DeleteObjectRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(onDelete(request));

        public override Task<ListObjectsV2Response> ListObjectsV2Async(
            ListObjectsV2Request request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ListObjectsV2Response
            {
                S3Objects = ListedKeys.Select(key => new S3Object { Key = key }).ToList(),
                IsTruncated = false,
            });
    }
}
