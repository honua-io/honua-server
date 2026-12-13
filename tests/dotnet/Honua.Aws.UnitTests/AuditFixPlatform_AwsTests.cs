// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon;
using Amazon.Batch;
using Amazon.Batch.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Honua.ControlPlane;
using Honua.FileStorage;
using Honua.TestKit.Attributes;

namespace Honua.Aws.UnitTests;

public sealed class AuditFixPlatform_AwsTests
{
    [UnitTest]
    public async Task INFRA02_AwsS3RangeReader_HandlesMultipartCompositeSha256AndMapsNotFound()
    {
        using var s3 = new StubS3Client();
        var reader = new AwsS3RangeReader(s3);

        // Multipart composite SHA-256 ("<base64>-<partCount>") must not throw FormatException.
        s3.ChecksumSha256 = "47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU=-4";
        var compositeMeta = await reader.GetObjectMetadataAsync("bucket", "large.tif");
        Assert.Equal(1024, compositeMeta.SizeBytes);
        Assert.Null(compositeMeta.ChecksumValue);
        Assert.Null(compositeMeta.ChecksumAlgorithm);

        // Standard single-part Base64 SHA-256 continues to normalize to hex.
        s3.ChecksumSha256 = "47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU=";
        var singlePartMeta = await reader.GetObjectMetadataAsync("bucket", "small.tif");
        Assert.Equal("sha256", singlePartMeta.ChecksumAlgorithm);
        Assert.Equal("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", singlePartMeta.ChecksumValue);

        // Missing objects must map to FileNotFoundException in both GetObjectMetadataAsync and ReadRangeStreamAsync.
        s3.ThrowNotFound = true;
        await Assert.ThrowsAsync<FileNotFoundException>(() => reader.GetObjectMetadataAsync("bucket", "missing.tif"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => reader.ReadRangeStreamAsync("bucket", "missing.tif", 0, 16));
    }

    [UnitTest]
    public void CJOB07_ValidateCredentialFreeCustomCodeDefinition_RejectsDangerousLoaderAndJobTokenEnv()
    {
        static JobDefinition MakeFargateDef(params Amazon.Batch.Model.KeyValuePair[] env) => new()
        {
            PlatformCapabilities = [PlatformCapability.FARGATE],
            ContainerProperties = new ContainerProperties
            {
                User = "1001:1001",
                Environment = [.. env],
            },
        };

        // Clean definition + clean override passes.
        AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(
            MakeFargateDef(new Amazon.Batch.Model.KeyValuePair { Name = "SAFE_VAR", Value = "1" }),
            [new AwsBatchEnvironmentOverride("USER_PARAM", "ok")]);

        // LD_PRELOAD in overrides must be rejected.
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(
                MakeFargateDef(),
                [new AwsBatchEnvironmentOverride("LD_PRELOAD", "/tmp/evil.so")]));

        // Case-variant HONUA_JOB_TOKEN in overrides must be rejected.
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(
                MakeFargateDef(),
                [new AwsBatchEnvironmentOverride("honua_job_token", "secret")]));

        // HTTPS_PROXY in container definition environment must be rejected.
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(
                MakeFargateDef(new Amazon.Batch.Model.KeyValuePair { Name = "HTTPS_PROXY", Value = "http://attacker.example" }),
                []));
    }

    [UnitTest]
    public void CJOB08_CloudWatchAndLambdaClients_RejectPlainHttpAndForeignEndpoints()
    {
        Assert.Throws<ArgumentException>(() =>
            AwsSdkCloudWatchMetricClient.CreateClient("us-east-1", "http://attacker.example"));
        Assert.Throws<ArgumentException>(() =>
            AwsSdkCloudWatchMetricClient.CreateClient("us-east-1", "https://attacker.example"));
        Assert.Throws<ArgumentException>(() =>
            AwsSdkCloudWatchMetricClient.CreateClient("us-east-1", "https://s3.us-east-1.amazonaws.com"));

        using var validCw = AwsSdkCloudWatchMetricClient.CreateClient("us-east-1", "https://monitoring.us-east-1.amazonaws.com");
        Assert.NotNull(validCw);
        using var localCw = AwsSdkCloudWatchMetricClient.CreateClient("us-east-1", "http://127.0.0.1:4566");
        Assert.NotNull(localCw);

        Assert.Throws<ArgumentException>(() =>
            AwsSdkLambdaAliasClient.CreateClient("us-east-1", "http://attacker.example"));
        Assert.Throws<ArgumentException>(() =>
            AwsSdkLambdaAliasClient.CreateClient("us-east-1", "https://attacker.example"));
        Assert.Throws<ArgumentException>(() =>
            AwsSdkLambdaAliasClient.CreateClient("us-east-1", "https://s3.us-east-1.amazonaws.com"));

        using var validLambda = AwsSdkLambdaAliasClient.CreateClient("us-east-1", "https://lambda.us-east-1.amazonaws.com");
        Assert.NotNull(validLambda);
        using var localLambda = AwsSdkLambdaAliasClient.CreateClient("us-east-1", "http://127.0.0.1:4566");
        Assert.NotNull(localLambda);
    }

    private sealed class StubS3Client()
        : AmazonS3Client(new AnonymousAWSCredentials(), new AmazonS3Config { RegionEndpoint = RegionEndpoint.USEast1 })
    {
        public string? ChecksumSha256 { get; set; }

        public bool ThrowNotFound { get; set; }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
        {
            if (ThrowNotFound)
            {
                throw new AmazonS3Exception("Not Found") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };
            }

            return Task.FromResult(new GetObjectMetadataResponse
            {
                ContentLength = 1024,
                ETag = "\"abc\"",
                ChecksumSHA256 = ChecksumSha256,
            });
        }

        public override Task<GetObjectResponse> GetObjectAsync(
            GetObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            if (ThrowNotFound)
            {
                throw new AmazonS3Exception("Not Found") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };
            }

            return Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream([1, 2, 3, 4]) });
        }
    }
}
