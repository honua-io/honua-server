// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Aws.UnitTests.Source.Features.FileStorage;

public sealed class AwsS3TransientErrorTests
{
    public static TheoryData<Exception> TransientS3Failures =>
    [
        new AmazonS3Exception("slow down") { StatusCode = HttpStatusCode.ServiceUnavailable, ErrorCode = "SlowDown" },
        new AmazonS3Exception("unavailable") { StatusCode = HttpStatusCode.ServiceUnavailable, ErrorCode = "ServiceUnavailable" },
        new TaskCanceledException("http client timeout"),
        new TimeoutException("s3 timeout"),
    ];

    [UnitTheory]
    [MemberData(nameof(TransientS3Failures))]
    public async Task FileStorage_ReadAndUploadTransientFailure_ThrowsServiceUnavailableWithRetryAfter(Exception failure)
    {
        using var client = new FaultingS3Client(_ => Task.FromException(failure));
        var storage = CreateStorage(client);

        var metadataError = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => storage.GetMetadataAsync("pmtiles/demo.pmtiles"));
        var downloadError = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => storage.DownloadAsync("attachments/1.bin"));
        using var payload = new MemoryStream([1, 2, 3, 4]);
        var uploadError = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => storage.UploadAsync(new FileUploadRequest
            {
                Content = payload,
                FileName = "sample.bin",
                ContentType = "application/octet-stream",
                SizeBytes = 4,
            }));

        Assert.True(metadataError.RetryAfterSeconds is > 0);
        Assert.True(downloadError.RetryAfterSeconds is > 0);
        Assert.True(uploadError.RetryAfterSeconds is > 0);
    }

    [UnitTheory]
    [MemberData(nameof(TransientS3Failures))]
    public async Task RangeReader_TransientFailure_ThrowsServiceUnavailableWithRetryAfter(Exception failure)
    {
        using var client = new FaultingS3Client(_ => Task.FromException(failure));
        var reader = new AwsS3RangeReader(client);

        var metadataError = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => reader.GetObjectMetadataAsync("bucket", "cog.tif"));
        var rangeError = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => reader.ReadRangeAsync("bucket", "cog.tif", 0, 16));

        Assert.True(metadataError.RetryAfterSeconds is > 0);
        Assert.True(rangeError.RetryAfterSeconds is > 0);
    }

    [UnitTest]
    public async Task StorageAndRangeReader_CallerCancellation_PreservesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var client = new FaultingS3Client(ct => Task.FromCanceled(ct));
        var storage = CreateStorage(client);
        var reader = new AwsS3RangeReader(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => storage.GetMetadataAsync("pmtiles/demo.pmtiles", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.GetObjectMetadataAsync("bucket", "cog.tif", cts.Token));
    }

    private static AwsS3FileStorage CreateStorage(IAmazonS3 client)
        => new(
            Options.Create(new CloudStorageOptions
            {
                Provider = CloudStorageProvider.AwsS3,
                AwsS3 = new AwsS3Options { BucketName = "bucket", Region = "us-east-1" },
            }),
            NullLogger<AwsS3FileStorage>.Instance,
            new StagedOutputS3UploadTests.DiscardedUploadProgress(),
            client);

    private sealed class FaultingS3Client(Func<CancellationToken, Task> onCall)
        : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override async Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
        {
            await onCall(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable.");
        }

        public override async Task<GetObjectResponse> GetObjectAsync(
            GetObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            await onCall(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable.");
        }

        public override async Task<PutObjectResponse> PutObjectAsync(
            PutObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            await onCall(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable.");
        }
    }
}
