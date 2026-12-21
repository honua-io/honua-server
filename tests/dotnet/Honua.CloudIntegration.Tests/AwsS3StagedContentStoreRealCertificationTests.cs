// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.FileStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.CloudIntegration.Tests;

// The S3 behaviour an emulator cannot qualify: signed streaming uploads of a forward-only body, conditional
// writes, encryption of assembled objects and multipart cleanup, all on live S3 with the workload's own
// credentials. A redirected endpoint skips every cell, so an emulator run can never report them as passed.
[Trait(CloudIntegrationTraits.Category, CloudIntegrationTraits.RealAwsCertification)]
public sealed class AwsS3StagedContentStoreRealCertificationTests : IClassFixture<RealAwsCertificationFixture>, IAsyncLifetime
{
    private const int Mebibyte = 1024 * 1024;
    private static readonly string[] _endpointOverrides = ["AWS_ENDPOINT_URL", "AWS_ENDPOINT_URL_S3"];

    private readonly RealAwsCertificationFixture _cert;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly AwsS3Options? _options;
    private readonly AmazonS3Client? _client;
    private readonly AwsS3StagedContentStore? _store;

    public AwsS3StagedContentStoreRealCertificationTests(RealAwsCertificationFixture cert)
    {
        _cert = cert;
        if (!IsLiveS3)
        {
            return;
        }

        _options = new AwsS3Options
        {
            BucketName = cert.ArtifactBucket!,
            Region = cert.Region,
            KeyPrefix = $"cert/{cert.RunId}",
        };
        _client = AwsS3FileStorage.CreateClient(_options);
        _store = new AwsS3StagedContentStore(
            Options.Create(new CloudStorageOptions { Provider = CloudStorageProvider.AwsS3, AwsS3 = _options }),
            Options.Create(new StagedUploadOptions()),
            NullLogger<AwsS3StagedContentStore>.Instance);
    }

    private bool IsLiveS3
        => _cert.S3ArtifactConfigured
           && _endpointOverrides.All(variable => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)));

    private string SessionPrefix => $"{_options!.KeyPrefix}/staged-uploads/{_sessionId:N}/";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_store is not null)
        {
            await _store.DeleteAllAsync(_sessionId);
        }

        _client?.Dispose();
    }

    [SkippableFact]
    public async Task WritePart_ForwardOnlyBody_IsSignedStreamedAndNeverReplacesAnObject()
    {
        SkipUnlessLiveS3();
        var content = RandomNumberGenerator.GetBytes(3 * Mebibyte);
        await using var body = ForwardOnly(content);

        var written = await _store!.WritePartAsync(_sessionId, new StagedPartContent(1, content.Length, body));

        written.Sha256.Should().Equal(SHA256.HashData(content));
        var conflict = await Assert.ThrowsAsync<AmazonS3Exception>(() => _client!.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _options!.BucketName,
            Key = SessionPrefix + S3StagedObjectKey.Parse(written.StorageKey).Name,
            ContentBody = "replacement",
            IfNoneMatch = "*",
        }));
        conflict.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
    }

    [SkippableFact]
    public async Task Assemble_MultipartContent_IsEncryptedBoundToItsETagAndLeavesNoUpload()
    {
        SkipUnlessLiveS3();
        var contents = new[] { 7 * Mebibyte, 7 * Mebibyte, 6 * Mebibyte }.Select(RandomNumberGenerator.GetBytes).ToArray();
        var parts = new List<StagedUploadPart>();
        for (var index = 0; index < contents.Length; index++)
        {
            var written = await _store!.WritePartAsync(
                _sessionId, new StagedPartContent(index + 1, contents[index].Length, new MemoryStream(contents[index])));
            parts.Add(new StagedUploadPart { Number = index + 1, SizeBytes = written.SizeBytes, Sha256 = written.Sha256, StorageKey = written.StorageKey });
        }

        var joined = await _store!.AssembleAsync(_sessionId, parts);

        joined.Sha256.Should().Equal(SHA256.HashData(contents.SelectMany(part => part).ToArray()));
        var metadata = await _client!.GetObjectMetadataAsync(
            _options!.BucketName, SessionPrefix + S3StagedObjectKey.Parse(joined.StorageKey).Name);
        metadata.ServerSideEncryptionMethod.Should().Be(ServerSideEncryptionMethod.AES256);
        metadata.ETag.Trim('"').Should().Be(S3StagedObjectKey.Parse(joined.StorageKey).ETag);
        await _store.DeleteAllExceptAsync(_sessionId, joined.StorageKey);
        (await ListUploadsAsync()).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task DeleteAll_AfterACrashedAssembly_AbortsTheUploadAndRemovesTheParts()
    {
        SkipUnlessLiveS3();
        await _store!.WritePartAsync(_sessionId, new StagedPartContent(1, 4, new MemoryStream("abcd"u8.ToArray())));
        await _client!.InitiateMultipartUploadAsync(_options!.BucketName, SessionPrefix + S3StagedObjectKey.NewName("content"));

        await _store.DeleteAllAsync(_sessionId);

        (await ListUploadsAsync()).Should().BeEmpty();
        (await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _options.BucketName, Prefix = SessionPrefix }))
            .S3Objects.Should().BeNullOrEmpty();
    }

    private void SkipUnlessLiveS3()
        => Skip.IfNot(
            IsLiveS3,
            "Real-S3 staged upload cells need HONUA_REALAWS_CERT_ENABLED=true, HONUA_REALAWS_CERT_ARTIFACT_BUCKET and no endpoint override.");

    private async Task<List<MultipartUpload>> ListUploadsAsync()
        => (await _client!.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = _options!.BucketName, Prefix = SessionPrefix }))
            .MultipartUploads ?? [];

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
}
