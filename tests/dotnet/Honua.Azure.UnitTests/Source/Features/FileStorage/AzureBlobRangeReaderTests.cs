// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Honua.Azure.UnitTests.Source.Features.FileStorage;

public sealed class AzureBlobRangeReaderTests
{
    [UnitTest]
    public async Task ReadRangeStreamAsync_NotFound_ThrowsFileNotFoundException()
    {
        var failure = new RequestFailedException(404, "missing");
        var client = CreateMockClient(blob =>
            blob.Setup(b => b.DownloadStreamingAsync(It.IsAny<BlobDownloadOptions>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure));
        var reader = new AzureBlobRangeReader(client);

        var exception = await Record.ExceptionAsync(() => reader.ReadRangeStreamAsync("bucket", "key", 0, 16));

        exception.Should().BeOfType<FileNotFoundException>().Which.InnerException.Should().BeSameAs(failure);
    }

    [UnitTest]
    public async Task GetObjectMetadataAsync_NotFound_ThrowsFileNotFoundException()
    {
        var failure = new RequestFailedException(404, "missing");
        var client = CreateMockClient(blob =>
            blob.Setup(b => b.GetPropertiesAsync(It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure));
        var reader = new AzureBlobRangeReader(client);

        var exception = await Record.ExceptionAsync(() => reader.GetObjectMetadataAsync("bucket", "key"));

        exception.Should().BeOfType<FileNotFoundException>().Which.InnerException.Should().BeSameAs(failure);
    }

    [UnitTest]
    public async Task ReadRangeAsync_InvalidRange_ThrowsArgumentOutOfRangeException()
    {
        var reader = new AzureBlobRangeReader(CreateMockClient(_ => { }));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadRangeAsync("bucket", "key", -1, 10));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadRangeAsync("bucket", "key", 0, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadRangeStreamAsync("bucket", "key", 0, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadRangeAsync("bucket", "key", long.MaxValue - 2, 10));
    }

    [UnitTest]
    public async Task ReadRangeAsync_OversizedResponse_ThrowsInvalidDataException()
    {
        var payload = new byte[12];
        var download = BlobsModelFactory.BlobDownloadStreamingResult(
            content: new MemoryStream(payload),
            details: BlobsModelFactory.BlobDownloadDetails(contentLength: payload.Length));
        var client = CreateMockClient(blob =>
            blob.Setup(b => b.DownloadStreamingAsync(It.IsAny<BlobDownloadOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Response.FromValue(download, Mock.Of<Response>())));
        var reader = new AzureBlobRangeReader(client);

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadRangeAsync("bucket", "key", 0, 8));
    }

    [UnitTest]
    public async Task ListFilesAsync_NonPositiveMaxResults_ReturnsEmptyWithoutRequest()
    {
        var options = Options.Create(new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AzureBlob,
            AzureBlob = new AzureBlobOptions
            {
                ConnectionString = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:1/devstoreaccount1;",
                ContainerName = "test"
            }
        });
        var storage = new AzureBlobFileStorage(
            options,
            NullLogger<AzureBlobFileStorage>.Instance,
            new NoOpUploadProgressStore());

        var zero = await storage.ListFilesAsync(maxResults: 0);
        var negative = await storage.ListFilesAsync(maxResults: -3);

        zero.Should().BeEmpty();
        negative.Should().BeEmpty();
    }

    private static BlobServiceClient CreateMockClient(Action<Mock<BlobClient>> configureBlob)
    {
        var blob = new Mock<BlobClient>();
        configureBlob(blob);
        var container = new Mock<BlobContainerClient>();
        container.Setup(c => c.GetBlobClient("key")).Returns(blob.Object);
        var client = new Mock<BlobServiceClient>();
        client.Setup(c => c.GetBlobContainerClient("bucket")).Returns(container.Object);
        return client.Object;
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
