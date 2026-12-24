// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Honua.Server.Tests.Features.Protocols.Cog;

internal static class CogObjectStoreEmulator
{
    public const string BucketEnv = "HONUA_TEST_S3_BUCKET";
    public const string RegionEnv = "HONUA_TEST_S3_REGION";
    public const string AccessKeyEnv = "HONUA_TEST_S3_ACCESS_KEY";
    public const string SecretKeyEnv = "HONUA_TEST_S3_SECRET_KEY";
    public const string ServiceUrlEnv = "HONUA_TEST_S3_SERVICE_URL";
    public const string ForcePathStyleEnv = "HONUA_TEST_S3_FORCE_PATH_STYLE";

    public static string Bucket => Read(BucketEnv)!;

    public static bool IsConfigured
        => new[] { BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv }.All(static name => !string.IsNullOrWhiteSpace(Read(name)));

    public static AmazonS3Client CreateClient()
        => new(
            new BasicAWSCredentials(Read(AccessKeyEnv), Read(SecretKeyEnv)),
            new AmazonS3Config
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(Read(RegionEnv)),
                ServiceURL = Read(ServiceUrlEnv),
                ForcePathStyle = bool.TryParse(Read(ForcePathStyleEnv), out var pathStyle) && pathStyle,
            });

    public static async Task UploadAsync(string objectKey, string path)
    {
        using var client = CreateClient();
        var buckets = await client.ListBucketsAsync();
        if (buckets.Buckets?.Any(static bucket => bucket.BucketName == Bucket) != true)
        {
            await client.PutBucketAsync(new PutBucketRequest { BucketName = Bucket });
        }

        await client.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = objectKey, FilePath = path });
    }

    private static string? Read(string name) => Environment.GetEnvironmentVariable(name);
}
