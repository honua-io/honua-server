// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests;

public partial class PostgresAttachmentStoreTests
{
    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    public async Task CommitSession_FileExceedsCurrentLimit_KeepsSessionAndPublishesNothing()
    {
        var sessions = await CreateUploadSessionStoreAsync();
        var key = await PrepareCommitSessionAsync(sessions, CreateSessionRequest());
        var publisher = new PostgresAttachmentStore(
            new TestDatabaseConnectionProvider(_database.DataSource), _fileStorage,
            NullLogger<PostgresAttachmentStore>.Instance, _schemaName,
            attachmentLimits: new AttachmentLimits
            {
                MaxAttachmentsPerFeature = 5,
                MaxAttachmentSize = 5,
                MaxTotalAttachmentSize = 1024
            }, migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!, schemaOptions: new AttachmentStoreSchemaOptions(null, _schemaName));
        var restarted = new PostgresAttachmentUploadSessionStore(
            new TestDatabaseConnectionProvider(_database.DataSource), _schemaName, publisher);
        await Assert.ThrowsAsync<ValidationException>(() => CommitPreparedSessionAsync(restarted, key));
        Assert.Empty(await publisher.ListAsync(TestLayerId, TestFeatureId));
        Assert.Equal(AttachmentUploadState.Uploading, (await sessions.GetAsync(key)).State);
    }

    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    public async Task UploadAndReplaceAsync_VeryLongExtension_SanitizesWithoutThrowingAndCapsAt200Chars()
    {
        var longFileName = "a." + new string('x', 205);
        var replacementName = "b." + new string('y', 210);
        Assert.True(FileUploadSecurity.SanitizeFileName(longFileName).Length <= 200);

        await using var uploadStream = new MemoryStream("v1"u8.ToArray());
        var created = await _attachmentStore.UploadAsync(
            TestLayerId, TestFeatureId, longFileName, "text/plain", uploadStream);
        Assert.InRange(created.Filename.Length, 1, 200);

        await using var replaceStream = new MemoryStream("v2"u8.ToArray());
        var replaced = await _attachmentStore.ReplaceAsync(
            TestLayerId, TestFeatureId, created.Id, replacementName, "text/plain", replaceStream);
        Assert.InRange(replaced.Filename.Length, 1, 200);
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    public async Task ReplaceAsync_ConcurrentReplacementsExceedingMaxTotalSize_EnforcesQuota()
    {
        const long featureId = 990714;
        var store = CreateQuotaLimitedStore(_fileStorage, maxTotalSize: 100);
        await using var seedA = new MemoryStream(new byte[40]);
        await using var seedB = new MemoryStream(new byte[40]);
        var first = await store.UploadAsync(TestLayerId, featureId, "a.txt", "text/plain", seedA);
        var second = await store.UploadAsync(TestLayerId, featureId, "b.txt", "text/plain", seedB);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyCount = 0;
        var barrierStorage = new UploadBarrierFileStorage(_fileStorage, () =>
        {
            if (Interlocked.Increment(ref readyCount) == 2)
            {
                gate.TrySetResult();
            }

            return gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        var concurrentStore = CreateQuotaLimitedStore(barrierStorage, maxTotalSize: 100);

        var outcomes = await Task.WhenAll(
            TryReplaceWithSizeAsync(concurrentStore, featureId, first.Id, "a-big.txt", 60),
            TryReplaceWithSizeAsync(concurrentStore, featureId, second.Id, "b-big.txt", 60));

        Assert.Equal(1, outcomes.Count(succeeded => succeeded));
        var stored = await store.ListAsync(TestLayerId, featureId);
        Assert.True(stored.Sum(item => item.Size) <= 100);
    }

    private PostgresAttachmentStore CreateQuotaLimitedStore(ICloudFileStorage storage, long maxTotalSize)
        => new(
            new TestDatabaseConnectionProvider(_database.DataSource),
            storage,
            NullLogger<PostgresAttachmentStore>.Instance,
            _schemaName,
            attachmentLimits: new AttachmentLimits
            {
                MaxAttachmentsPerFeature = 5,
                MaxAttachmentSize = maxTotalSize,
                MaxTotalAttachmentSize = maxTotalSize
            },
            migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!,
            schemaOptions: new AttachmentStoreSchemaOptions(null, _schemaName));

    private static async Task<bool> TryReplaceWithSizeAsync(
        PostgresAttachmentStore store, long featureId, long id, string name, int byteCount)
    {
        try
        {
            await using var stream = new MemoryStream(new byte[byteCount]);
            await store.ReplaceAsync(TestLayerId, featureId, id, name, "text/plain", stream);
            return true;
        }
        catch (ValidationException)
        {
            return false;
        }
    }

    [UnitTest]
    [Operation(Operations.UpdateAttachment)]
    public async Task UpdateAttachmentHandler_WhenStoreThrowsValidationException_Returns400()
    {
        var store = Substitute.For<IAttachmentStore>();
        store.GetAsync(1, 10, 4, Arg.Any<CancellationToken>())
            .Returns(Attachment.Create(4, 10, 1, "old.txt", "text/plain", 3, DateTime.UtcNow, "old-key"));
        store.ListAsync(1, 10, Arg.Any<CancellationToken>()).Returns([]);
        store.ReplaceAsync(1, 10, 4, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Attachment>(new ValidationException("Total attachment size would exceed maximum allowed")));

        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
        var bytes = Encoding.UTF8.GetBytes("hello");
        var formFile = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "attachment", "note.txt")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/plain"
        };

        var result = await AttachmentHandler.UpdateAttachmentAsync(
            context, 1, 10, 4, formFile, "k", store, new AttachmentLimits(), new FileUploadSecurityOptions(),
            NullLogger<AttachmentOperations>.Instance, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(400, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    public async Task ReplaceAsync_ConcurrentReplacementsOnSameAttachment_CleansUpBothSupersededBlobs()
    {
        const long featureId = 990715;
        var initial = await CreateTestAttachment("v1.txt", "text/plain", featureId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadedCount = 0;
        var uploadedKeys = new List<string>();
        var barrierStorage = new UploadBarrierFileStorage(_fileStorage, fileId =>
        {
            lock (uploadedKeys)
            {
                uploadedKeys.Add(fileId);
            }

            if (Interlocked.Increment(ref uploadedCount) == 2)
            {
                gate.TrySetResult();
            }

            return gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        var concurrentStore = new PostgresAttachmentStore(
            new TestDatabaseConnectionProvider(_database.DataSource),
            barrierStorage,
            NullLogger<PostgresAttachmentStore>.Instance,
            _schemaName,
            migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!,
            schemaOptions: new AttachmentStoreSchemaOptions(null, _schemaName));

        await Task.WhenAll(
            Task.Run(async () =>
            {
                await using var s = new MemoryStream("replacement-b"u8.ToArray());
                await concurrentStore.ReplaceAsync(TestLayerId, featureId, initial.Id, "v2.txt", "text/plain", s);
            }),
            Task.Run(async () =>
            {
                await using var s = new MemoryStream("replacement-c"u8.ToArray());
                await concurrentStore.ReplaceAsync(TestLayerId, featureId, initial.Id, "v3.txt", "text/plain", s);
            }));

        var winner = (await _attachmentStore.GetAsync(TestLayerId, featureId, initial.Id))!.Value;
        Assert.True(await _fileStorage.ExistsAsync(winner.StoragePath));
        Assert.False(await _fileStorage.ExistsAsync(initial.StoragePath));
        var supersededUpload = Assert.Single(uploadedKeys, key => key != winner.StoragePath);
        Assert.False(await _fileStorage.ExistsAsync(supersededUpload));
    }

    private sealed class UploadBarrierFileStorage : ICloudFileStorage
    {
        private readonly ICloudFileStorage _inner;
        private readonly Func<string, Task> _afterUpload;

        public UploadBarrierFileStorage(ICloudFileStorage inner, Func<Task> afterUpload)
            : this(inner, _ => afterUpload())
        {
        }

        public UploadBarrierFileStorage(ICloudFileStorage inner, Func<string, Task> afterUpload)
        {
            _inner = inner;
            _afterUpload = afterUpload;
        }

        public CloudStorageProvider Provider => _inner.Provider;

        public async Task<UploadResult> UploadAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
        {
            var result = await _inner.UploadAsync(request, cancellationToken);
            if (result.Success && result.File is not null)
            {
                await _afterUpload(result.File.FileId);
            }

            return result;
        }

        public Task<UploadResult> UploadAsync(ByteArrayUploadRequest request, CancellationToken cancellationToken = default)
            => _inner.UploadAsync(request, cancellationToken);
        public Task<UploadProgress?> GetUploadProgressAsync(string uploadId, CancellationToken cancellationToken = default)
            => _inner.GetUploadProgressAsync(uploadId, cancellationToken);
        public Task<bool> CancelUploadAsync(string uploadId, CancellationToken cancellationToken = default)
            => _inner.CancelUploadAsync(uploadId, cancellationToken);
        public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
            => _inner.GetActiveUploadsAsync(cancellationToken);
        public Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default)
            => _inner.DownloadAsync(fileId, cancellationToken);
        public Task<byte[]?> DownloadBytesAsync(string fileId, CancellationToken cancellationToken = default)
            => _inner.DownloadBytesAsync(fileId, cancellationToken);
        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(fileId, cancellationToken);
        public Task<BatchUploadResult> UploadBatchAsync(BatchUploadRequest request, CancellationToken cancellationToken = default)
            => _inner.UploadBatchAsync(request, cancellationToken);
        public Task<int> DeleteBatchAsync(string batchId, CancellationToken cancellationToken = default)
            => _inner.DeleteBatchAsync(batchId, cancellationToken);
        public Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
            => _inner.GetMetadataAsync(fileId, cancellationToken);
        public Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default)
            => _inner.ExistsAsync(fileId, cancellationToken);
        public Task<IReadOnlyList<CloudFile>> ListFilesAsync(string? folder = null, int maxResults = 1000, bool includeMetadata = true, CancellationToken cancellationToken = default)
            => _inner.ListFilesAsync(folder, maxResults, includeMetadata, cancellationToken);
        public Task<string?> GetPresignedUrlAsync(string fileId, TimeSpan? expiresIn = null, CancellationToken cancellationToken = default)
            => _inner.GetPresignedUrlAsync(fileId, expiresIn, cancellationToken);
        public Task<(string Url, string FileId)?> GetPresignedUploadUrlAsync(string fileName, string contentType, TimeSpan? expiresIn = null, string? folder = null, CancellationToken cancellationToken = default)
            => _inner.GetPresignedUploadUrlAsync(fileName, contentType, expiresIn, folder, cancellationToken);
        public Task<int> CleanupExpiredFilesAsync(CancellationToken cancellationToken = default)
            => _inner.CleanupExpiredFilesAsync(cancellationToken);
    }
}
