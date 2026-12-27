// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Azure.Core.Pipeline;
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
        var handler = new BlobListAndDeleteHandler([]);
        var storage = CreateStorage(handler, "/audit-chain/");

        (await storage.DeleteAsync(key)).Should().BeFalse();
        (await storage.DeleteIfMatchAsync(key, "\"etag\"")).Should().BeFalse();

        handler.DeletedBlobs.Should().BeEmpty();
    }

    [UnitTest]
    public async Task DeleteBatchAsync_ByPrefix_SkipsProtectedBlobsAndDeletesUnprotectedBlobs()
    {
        var handler = new BlobListAndDeleteHandler(
        [
            BlobsModelFactory.BlobItem(name: "exports/audit-chain/head.json"),
            BlobsModelFactory.BlobItem(name: "/exports/audit-chain/anchor-2.json"),
            BlobsModelFactory.BlobItem(name: "exports/tmp.json"),
        ]);
        var storage = CreateStorage(handler, "exports/audit-chain");

        var deleted = await storage.DeleteBatchAsync("exports");

        deleted.Should().Be(1);
        handler.DeletedBlobs.Should().Equal("exports/tmp.json");
    }

    [UnitTest]
    public async Task CleanupExpiredFilesAsync_ExpiredProtectedBlob_IsSkippedWhileExpiredUnprotectedBlobIsDeleted()
    {
        var expired = DateTimeOffset.UtcNow.AddHours(-1).ToString("O", CultureInfo.InvariantCulture);
        var future = DateTimeOffset.UtcNow.AddHours(1).ToString("O", CultureInfo.InvariantCulture);
        var handler = new BlobListAndDeleteHandler(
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
        var storage = CreateStorage(handler, "audit-chain");

        var cleaned = await storage.CleanupExpiredFilesAsync();

        cleaned.Should().Be(1);
        handler.DeletedBlobs.Should().Equal("uploads/expired.bin");
    }

    [UnitTest]
    public async Task DeletePaths_WithConfiguredBlobPrefix_StillProtectFoldersUnderPrefix()
    {
        var expired = DateTimeOffset.UtcNow.AddHours(-1).ToString("O", CultureInfo.InvariantCulture);
        var handler = new BlobListAndDeleteHandler(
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
        var storage = CreateStorage(handler, "exports/audit-chain", blobPrefix: "/tenant-a/prod/");

        (await storage.DeleteAsync("tenant-a/prod/exports/audit-chain/head.json")).Should().BeFalse();
        (await storage.DeleteAsync("/tenant-a/prod/exports/audit-chain/head.json")).Should().BeFalse();
        (await storage.DeleteIfMatchAsync("tenant-a/prod/exports/audit-chain/head.json", "\"etag\"")).Should().BeFalse();

        var batchDeleted = await storage.DeleteBatchAsync("exports");
        batchDeleted.Should().Be(1);
        handler.DeletedBlobs.Should().Equal("tenant-a/prod/exports/tmp.json");

        handler.DeletedBlobs.Clear();
        var cleaned = await storage.CleanupExpiredFilesAsync();
        cleaned.Should().Be(2);
        handler.DeletedBlobs.Should().Equal("tenant-a/prod/exports/tmp.json", "tenant-a/prod/uploads/expired.bin");
    }

    private static AzureBlobFileStorage CreateStorage(
        BlobListAndDeleteHandler handler,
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
        var clientOptions = new BlobClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(handler)),
            Retry = { MaxRetries = 0 },
        };
        var containerClient = new BlobContainerClient(
            new Uri("https://example.blob.core.windows.net/unit-test-container"),
            clientOptions);
        var dependencies = new AzureBlobFileStorage.AzureBlobStorageDependencies(
            Options.Create(options),
            NullLogger<AzureBlobFileStorage>.Instance,
            DispatchProxy.Create<IUploadProgressStore, DiscardedProgressStoreProxy>());
        return new AzureBlobFileStorage(dependencies, containerClient);
    }

#pragma warning disable CA1852 // DispatchProxy subclasses this proxy type at runtime.
    private class DiscardedProgressStoreProxy : DispatchProxy
#pragma warning restore CA1852
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IUploadProgressStore.SetProgressAsync) or nameof(IUploadProgressStore.DeleteProgressAsync) => Task.CompletedTask,
            nameof(IUploadProgressStore.TrySetUnlessEndedAsync) => Task.FromResult(true),
            nameof(IUploadProgressStore.GetProgressAsync) => Task.FromResult<UploadProgress?>(null),
            nameof(IUploadProgressStore.GetActiveUploadIdsAsync) => Task.FromResult<IReadOnlyList<string>>([]),
            nameof(IUploadProgressStore.GetActiveUploadsAsync) => Task.FromResult<IReadOnlyList<UploadProgress>>([]),
            _ => throw new NotSupportedException(targetMethod?.Name),
        };
    }

    private sealed class BlobListAndDeleteHandler(IReadOnlyList<BlobItem> blobs) : HttpMessageHandler
    {
        private const string ContainerPrefix = "/unit-test-container/";

        public List<string> DeletedBlobs { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Get && uri.Query.Contains("comp=list", StringComparison.Ordinal))
            {
                return Task.FromResult(BuildListResponse(uri));
            }

            if (request.Method == HttpMethod.Delete)
            {
                var path = Uri.UnescapeDataString(uri.AbsolutePath);
                if (path.StartsWith(ContainerPrefix, StringComparison.Ordinal))
                {
                    DeletedBlobs.Add(path[ContainerPrefix.Length..]);
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private HttpResponseMessage BuildListResponse(Uri uri)
        {
            var prefix = ReadPrefix(uri.Query);
            var matched = string.IsNullOrEmpty(prefix)
                ? blobs
                : blobs.Where(b => b.Name.TrimStart('/').StartsWith(prefix.TrimStart('/'), StringComparison.Ordinal));
            var doc = new XDocument(
                new XElement(
                    "EnumerationResults",
                    new XElement("Blobs", matched.Select(ToBlobElement)),
                    new XElement("NextMarker")));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(doc.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/xml"),
            };
        }

        private static string? ReadPrefix(string query)
        {
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("prefix=", StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(part["prefix=".Length..].Replace('+', ' '));
                }
            }

            return null;
        }

        private static XElement ToBlobElement(BlobItem item)
        {
            var metadata = item.Metadata is null
                ? new XElement("Metadata")
                : new XElement("Metadata", item.Metadata.Select(pair => new XElement(pair.Key, pair.Value)));
            return new XElement(
                "Blob",
                new XElement("Name", item.Name),
                new XElement("Properties", new XElement("Last-Modified", DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture))),
                metadata);
        }
    }
}
