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

        var (barrierStorage, _) = CreateUploadBarrierStorage(2);
        var concurrentStore = CreateQuotaLimitedStore(barrierStorage, maxTotalSize: 100);

        var outcomes = await Task.WhenAll(
            TryReplaceWithSixtyBytesAsync(concurrentStore, first),
            TryReplaceWithSixtyBytesAsync(concurrentStore, second));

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

    private static async Task<bool> TryReplaceWithSixtyBytesAsync(PostgresAttachmentStore store, Attachment target)
    {
        try
        {
            await using var stream = new MemoryStream(new byte[60]);
            await store.ReplaceAsync(target.LayerId, target.FeatureId, target.Id, "big.txt", "text/plain", stream);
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
            Request = { Path = "/rest/services/default/FeatureServer/1/10/updateAttachment" },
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
        var (barrierStorage, uploadedKeys) = CreateUploadBarrierStorage(2);
        var concurrentStore = new PostgresAttachmentStore(
            new TestDatabaseConnectionProvider(_database.DataSource),
            barrierStorage,
            NullLogger<PostgresAttachmentStore>.Instance,
            _schemaName,
            migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!,
            schemaOptions: new AttachmentStoreSchemaOptions(null, _schemaName));

        await Task.WhenAll(
            ReplaceContentAsync(concurrentStore, initial, "replacement-b"),
            ReplaceContentAsync(concurrentStore, initial, "replacement-c"));

        var winner = (await _attachmentStore.GetAsync(TestLayerId, featureId, initial.Id))!.Value;
        Assert.True(await _fileStorage.ExistsAsync(winner.StoragePath));
        Assert.False(await _fileStorage.ExistsAsync(initial.StoragePath));
        var supersededUpload = Assert.Single(uploadedKeys, key => key != winner.StoragePath);
        Assert.False(await _fileStorage.ExistsAsync(supersededUpload));
    }

    private static async Task ReplaceContentAsync(PostgresAttachmentStore store, Attachment target, string payload)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        await store.ReplaceAsync(target.LayerId, target.FeatureId, target.Id, "replaced.txt", "text/plain", stream);
    }

    private (ICloudFileStorage Storage, List<string> UploadedKeys) CreateUploadBarrierStorage(int participants)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadedCount = 0;
        var uploadedKeys = new List<string>();
        var proxy = Substitute.For<ICloudFileStorage>();
        proxy.Provider.Returns(_fileStorage.Provider);
        proxy.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var result = await _fileStorage.UploadAsync(call.ArgAt<FileUploadRequest>(0), call.ArgAt<CancellationToken>(1));
                if (result.Success && result.File is not null)
                {
                    lock (uploadedKeys)
                    {
                        uploadedKeys.Add(result.File.FileId);
                    }

                    if (Interlocked.Increment(ref uploadedCount) == participants)
                    {
                        gate.TrySetResult();
                    }

                    await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                return result;
            });
        proxy.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _fileStorage.DeleteAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _fileStorage.ExistsAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        return (proxy, uploadedKeys);
    }
}
