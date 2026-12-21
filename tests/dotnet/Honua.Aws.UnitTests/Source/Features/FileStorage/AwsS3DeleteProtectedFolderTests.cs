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

public sealed class AwsS3DeleteProtectedFolderTests
{
    [UnitTheory]
    [InlineData("audit-chain/head.json")]
    [InlineData("/audit-chain/head.json")]
    public async Task Delete_KeyInProtectedFolder_IsRefused(string key)
    {
        using var client = new RecordingS3Client();
        var storage = Storage(client, "/audit-chain/");

        Assert.False(await storage.DeleteAsync(key));
        Assert.False(await storage.DeleteIfMatchAsync(key, "\"etag\""));

        Assert.Empty(client.DeletedKeys);
    }

    [UnitTest]
    public async Task Delete_KeyOutsideProtectedFolder_StillDeletes()
    {
        using var client = new RecordingS3Client();
        var storage = Storage(client, "audit-chain");

        Assert.True(await storage.DeleteAsync("audit-chain-other/head.json"));
        Assert.True(await storage.DeleteIfMatchAsync("attachments/1.png", "\"etag\""));

        Assert.Equal(["audit-chain-other/head.json", "attachments/1.png"], client.DeletedKeys);
    }

    private static AwsS3FileStorage Storage(IAmazonS3 client, string protectedFolder)
    {
        var options = new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options { BucketName = "bucket", Region = "us-east-1" },
        };
        options.DeleteProtectedFolders.Add(protectedFolder);
        return new AwsS3FileStorage(
            Options.Create(options),
            NullLogger<AwsS3FileStorage>.Instance,
            new StagedOutputS3UploadTests.DiscardedUploadProgress(),
            client);
    }

    private sealed class RecordingS3Client() : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public List<string> DeletedKeys { get; } = [];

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
        {
            DeletedKeys.Add(request.Key);
            return Task.FromResult(new DeleteObjectResponse());
        }
    }
}
