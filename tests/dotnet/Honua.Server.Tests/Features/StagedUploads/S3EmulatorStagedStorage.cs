// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads;
using Honua.FileStorage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

// The S3 emulator the Emulators collection starts, under a key prefix of its own so tests never see each
// other's objects. Tests reach around the store through Client to inspect or damage what it stored.
internal sealed class S3EmulatorStagedStorage : IDisposable
{
    private readonly AmazonS3Client _client;

    public S3EmulatorStagedStorage()
    {
        Options = new AwsS3Options
        {
            BucketName = Required("HONUA_TEST_S3_BUCKET"),
            Region = Required("HONUA_TEST_S3_REGION"),
            AccessKeyId = Required("HONUA_TEST_S3_ACCESS_KEY"),
            SecretAccessKey = Required("HONUA_TEST_S3_SECRET_KEY"),
            ServiceUrl = Required("HONUA_TEST_S3_SERVICE_URL"),
            ForcePathStyle = true,
            KeyPrefix = $"staged-tests-{Guid.NewGuid():N}",
        };
        _client = AwsS3FileStorage.CreateClient(Options);
    }

    public AwsS3Options Options { get; }

    // Text that would reveal where or how content is stored if it ever reached a client, a row or a log.
    public IReadOnlyList<string> LocationMarkers
        => [Options.BucketName, Options.KeyPrefix!, "staged-uploads/", Options.ServiceUrl!, "uploadId", "X-Amz-", "AKIA", "s3://"];

    private string StagedRoot => $"{Options.KeyPrefix}/staged-uploads/";

    public AwsS3StagedContentStore NewStore(StagedUploadOptions? staged = null, ILogger<AwsS3StagedContentStore>? logger = null)
        => new(
            Microsoft.Extensions.Options.Options.Create(new CloudStorageOptions { Provider = CloudStorageProvider.AwsS3, AwsS3 = Options }),
            Microsoft.Extensions.Options.Options.Create(staged ?? new StagedUploadOptions()),
            logger ?? NullLogger<AwsS3StagedContentStore>.Instance);

    public async Task EnsureBucketAsync()
    {
        if (!await AmazonS3Util.DoesS3BucketExistV2Async(_client, Options.BucketName))
        {
            await _client.PutBucketAsync(new PutBucketRequest { BucketName = Options.BucketName });
        }
    }

    public async Task<IReadOnlyList<string>> StorageKeysAsync(string namePrefix)
        => [.. (await ListAsync()).Where(stored => NameOf(stored.Key).StartsWith(namePrefix, StringComparison.Ordinal))
            .Select(stored => S3StagedObjectKey.Written(NameOf(stored.Key), stored.ETag).Format())];

    public async Task<IReadOnlyList<string>> OpenUploadKeysAsync()
    {
        var uploads = await _client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Options.BucketName, Prefix = StagedRoot });
        return [.. (uploads.MultipartUploads ?? []).Select(upload => upload.Key)];
    }

    public async Task<string> StartUploadAsync(Guid sessionId)
    {
        var key = $"{StagedRoot}{sessionId:N}/{S3StagedObjectKey.NewName("content")}";
        await _client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = Options.BucketName, Key = key });
        return key;
    }

    public async Task DeleteAsync(string namePrefix)
    {
        foreach (var stored in (await ListAsync()).Where(stored => NameOf(stored.Key).StartsWith(namePrefix, StringComparison.Ordinal)))
        {
            await _client.DeleteObjectAsync(Options.BucketName, stored.Key);
        }
    }

    public async Task OverwriteAsync(string namePrefix, byte[] content)
    {
        foreach (var stored in (await ListAsync()).Where(stored => NameOf(stored.Key).StartsWith(namePrefix, StringComparison.Ordinal)))
        {
            await _client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = Options.BucketName,
                Key = stored.Key,
                InputStream = new MemoryStream(content),
            });
        }
    }

    public async Task RemoveEverythingAsync()
    {
        foreach (var key in await OpenUploadKeysAsync())
        {
            var uploads = await _client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Options.BucketName, Prefix = key });
            foreach (var upload in uploads.MultipartUploads ?? [])
            {
                await _client.AbortMultipartUploadAsync(Options.BucketName, upload.Key, upload.UploadId);
            }
        }

        await DeleteAsync(string.Empty);
    }

    public void Dispose() => _client.Dispose();

    private async Task<List<S3Object>> ListAsync()
    {
        var listed = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Options.BucketName, Prefix = StagedRoot });
        return listed.S3Objects ?? [];
    }

    private static string NameOf(string objectKey) => objectKey[(objectKey.LastIndexOf('/') + 1)..];

    private static string Required(string variable)
        => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"{variable} is set by the Emulators collection fixture.");
}
