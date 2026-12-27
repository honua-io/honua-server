// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Azure.UnitTests.Source.Features.FileStorage;

public sealed class AzureBlobDeleteProtectedFolderTests
{
    [UnitTheory]
    [InlineData("audit-chain/head.json")]
    [InlineData("/audit-chain/head.json")]
    public async Task Delete_KeyInProtectedFolder_IsRefused(string key)
    {
        var container = new RecordingBlobContainerClient([]);
        var storage = CreateStorage(container, "/audit-chain/");

        (await storage.DeleteAsync(key)).Should().BeFalse();
        (await storage.DeleteIfMatchAsync(key, "\"etag\"")).Should().BeFalse();

        container.DeletedBlobs.Should().BeEmpty();
    }

    [UnitTest]
    public async Task DeleteBatchAsync_ByPrefix_SkipsProtectedBlobsAndDeletesUnprotectedBlobs()
    {
        var container = new RecordingBlobContainerClient(
        [
            BlobsModelFactory.BlobItem(name: "exports/audit-chain/head.json"),
            BlobsModelFactory.BlobItem(name: "/exports/audit-chain/anchor-2.json"),
            BlobsModelFactory.BlobItem(name: "exports/tmp.json"),
        ]);
        var storage = CreateStorage(container, "exports/audit-chain");

        var deleted = await storage.DeleteBatchAsync("exports");

        deleted.Should().Be(1);
        container.DeletedBlobs.Should().Equal("exports/tmp.json");
    }

    [UnitTest]
    public async Task CleanupExpiredFilesAsync_ExpiredProtectedBlob_IsSkippedWhileExpiredUnprotectedBlobIsDeleted()
    {
        var expired = DateTimeOffset.UtcNow.AddHours(-1).ToString("O", CultureInfo.InvariantCulture);
        var future = DateTimeOffset.UtcNow.AddHours(1).ToString("O", CultureInfo.InvariantCulture);
        var container = new RecordingBlobContainerClient(
        [
            BlobsModelFactory.BlobItem(
                name: "audit-chain/head.json",
                metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["honua-expires-at"] = expired }),
            BlobsModelFactory.BlobItem(
                name: "uploads/expired.bin",
                metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["honua-expires-at"] = expired }),
            BlobsModelFactory.BlobItem(
                name: "uploads/fresh.bin",
                metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["honua-expires-at"] = future }),
        ]);
        var storage = CreateStorage(container, "audit-chain");

        var cleaned = await storage.CleanupExpiredFilesAsync();

        cleaned.Should().Be(1);
        container.DeletedBlobs.Should().Equal("uploads/expired.bin");
    }

    [UnitTest]
    public async Task DeletePaths_WithConfiguredBlobPrefix_StillProtectFoldersUnderPrefix()
    {
        var expired = DateTimeOffset.UtcNow.AddHours(-1).ToString("O", CultureInfo.InvariantCulture);
        var container = new RecordingBlobContainerClient(
        [
            BlobsModelFactory.BlobItem(
                name: "tenant-a/prod/exports/audit-chain/head.json",
                metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["honua-expires-at"] = expired }),
            BlobsModelFactory.BlobItem(
                name: "tenant-a/prod/exports/tmp.json",
                metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["honua-expires-at"] = expired }),
            BlobsModelFactory.BlobItem(
                name: "tenant-a/prod/uploads/expired.bin",
                metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["honua-expires-at"] = expired }),
        ]);
        var storage = CreateStorage(container, "exports/audit-chain", blobPrefix: "/tenant-a/prod/");

        (await storage.DeleteAsync("tenant-a/prod/exports/audit-chain/head.json")).Should().BeFalse();
        (await storage.DeleteAsync("/tenant-a/prod/exports/audit-chain/head.json")).Should().BeFalse();
        (await storage.DeleteIfMatchAsync("tenant-a/prod/exports/audit-chain/head.json", "\"etag\"")).Should().BeFalse();

        var batchDeleted = await storage.DeleteBatchAsync("exports");
        batchDeleted.Should().Be(1);
        container.DeletedBlobs.Should().Equal("tenant-a/prod/exports/tmp.json");

        container.DeletedBlobs.Clear();
        var cleaned = await storage.CleanupExpiredFilesAsync();
        cleaned.Should().Be(2);
        container.DeletedBlobs.Should().Equal("tenant-a/prod/exports/tmp.json", "tenant-a/prod/uploads/expired.bin");
    }

    private static AzureBlobFileStorage CreateStorage(
        BlobContainerClient containerClient,
        string protectedFolder,
        string? blobPrefix = null)
    {
        var options = new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AzureBlob,
            AzureBlob = new AzureBlobOptions
            {
                ContainerName = "unit-test-container",
                BlobPrefix = blobPrefix,
            },
        };
        options.DeleteProtectedFolders.Add(protectedFolder);
        return new AzureBlobFileStorage(
            Options.Create(options),
            NullLogger<AzureBlobFileStorage>.Instance,
            new DiscardedUploadProgressStore(),
            containerClient);
    }

    private sealed class DiscardedUploadProgressStore : IUploadProgressStore
    {
        public Task SetProgressAsync(string uploadId, UploadProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> TrySetUnlessEndedAsync(UploadProgress progress, TimeSpan ttl, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<UploadProgress?> GetProgressAsync(string uploadId, CancellationToken cancellationToken = default)
            => Task.FromResult<UploadProgress?>(null);

        public Task DeleteProgressAsync(string uploadId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetActiveUploadIdsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<UploadProgress>>([]);
    }

    private sealed class RecordingBlobContainerClient(IReadOnlyList<BlobItem> blobs) : BlobContainerClient
    {
        public List<string> DeletedBlobs { get; } = [];

        public override AsyncPageable<BlobItem> GetBlobsAsync(
            BlobTraits traits = BlobTraits.None,
            BlobStates states = BlobStates.None,
            string? prefix = null,
            CancellationToken cancellationToken = default)
        {
            var matched = string.IsNullOrEmpty(prefix)
                ? blobs
                : blobs.Where(b => b.Name.TrimStart('/').StartsWith(prefix.TrimStart('/'), StringComparison.Ordinal)).ToList();
            return AsyncPageable<BlobItem>.FromPages([Page<BlobItem>.FromValues(matched, null, new StubResponse())]);
        }

        public override BlobClient GetBlobClient(string blobName)
            => new RecordingBlobClient(blobName, DeletedBlobs);
    }

    private sealed class RecordingBlobClient(string blobName, List<string> deletedBlobs) : BlobClient
    {
        public override Task<Response<bool>> DeleteIfExistsAsync(
            DeleteSnapshotsOption snapshotsOption = DeleteSnapshotsOption.None,
            BlobRequestConditions? conditions = null,
            CancellationToken cancellationToken = default)
        {
            deletedBlobs.Add(blobName);
            return Task.FromResult(Response.FromValue(true, new StubResponse()));
        }
    }

    private sealed class StubResponse : Response
    {
        public override int Status => 200;

        public override string ReasonPhrase => "OK";

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose()
        {
        }

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
    }
}
