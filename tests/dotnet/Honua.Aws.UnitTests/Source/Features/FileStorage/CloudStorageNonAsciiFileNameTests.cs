// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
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

public sealed class CloudStorageNonAsciiFileNameTests
{
    [UnitTheory]
    [InlineData("données_café.geojson")]
    [InlineData("über-straße_東京 (1).zip")]
    [InlineData("UTF-8''literal-prefix.csv")]
    public void BuildMetadata_NonAsciiOrPrefixFileName_EmitsAsciiHeaderAndRoundTrips(string fileName)
    {
        var metadata = CloudStorageMetadata.BuildMetadata(ImmutableDictionary<string, string>.Empty, fileName, expiresAt: null);
        var encoded = metadata[CloudStorageMetadata.FileNameKey];

        Assert.All(encoded, ch => Assert.InRange((int)ch, 0x20, 0x7E));
        Assert.Equal(fileName, CloudStorageMetadata.GetFileName(metadata));
    }

    [UnitTest]
    public void BuildMetadata_PlainAsciiFileName_StaysUnchangedForBackwardsCompatibility()
    {
        var metadata = CloudStorageMetadata.BuildMetadata(ImmutableDictionary<string, string>.Empty, "parcels.zip", expiresAt: null);

        Assert.Equal("parcels.zip", metadata[CloudStorageMetadata.FileNameKey]);
        Assert.Equal("parcels.zip", CloudStorageMetadata.GetFileName(metadata));
    }

    [UnitTest]
    public async Task AwsS3UploadAndGetMetadata_NonAsciiFileName_SendsAsciiMetadataAndRoundTrips()
    {
        const string fileName = "données_café_東京.geojson";
        using var client = new MetadataCapturingS3Client();
        var options = new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options { BucketName = "bucket", Region = "us-east-1" },
        };
        var storage = new AwsS3FileStorage(
            Options.Create(options),
            NullLogger<AwsS3FileStorage>.Instance,
            new StagedOutputS3UploadTests.DiscardedUploadProgress(),
            client);

        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("{}"), writable: false);
        var upload = await storage.UploadAsync(new FileUploadRequest
        {
            Content = payload,
            FileName = fileName,
            ContentType = "application/geo+json",
            SizeBytes = payload.Length,
        });

        Assert.True(upload.Success, upload.ErrorMessage);
        Assert.NotNull(client.StoredFileNameHeader);
        Assert.All(client.StoredFileNameHeader!, ch => Assert.InRange((int)ch, 0x20, 0x7E));

        var retrieved = await storage.GetMetadataAsync(upload.File!.FileId);
        Assert.NotNull(retrieved);
        Assert.Equal(fileName, retrieved!.FileName);
    }

    private sealed class MetadataCapturingS3Client() : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        private readonly Dictionary<string, string> _storedMetadata = new(StringComparer.OrdinalIgnoreCase);

        public string? StoredFileNameHeader { get; private set; }

        public override Task<PutObjectResponse> PutObjectAsync(
            PutObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            foreach (var key in request.Metadata.Keys)
            {
                var value = request.Metadata[key];
                Assert.All(value, ch => Assert.InRange((int)ch, 0x20, 0x7E));
                _storedMetadata[key] = value;
            }

            StoredFileNameHeader = request.Metadata[CloudStorageMetadata.FileNameKey];
            return Task.FromResult(new PutObjectResponse { ETag = "\"etag-1\"" });
        }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
        {
            var response = new GetObjectMetadataResponse
            {
                ETag = "\"etag-1\"",
                Headers = { ContentLength = 2, ContentType = "application/geo+json" },
            };
            foreach (var pair in _storedMetadata)
            {
                response.Metadata[pair.Key] = pair.Value;
            }

            return Task.FromResult(response);
        }
    }
}
