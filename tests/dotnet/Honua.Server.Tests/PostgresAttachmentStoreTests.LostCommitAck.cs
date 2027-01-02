// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Server.Tests;

public partial class PostgresAttachmentStoreTests
{
    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    public Task UploadAsync_WhenCommitAcknowledgementIsLost_RetainsCommittedObject()
        => AssertLostAcknowledgementRetainsUploadAsync(limits: null);

    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    public Task UploadAsync_WhenQuotaTransactionAcknowledgementIsLost_RetainsCommittedObject()
        => AssertLostAcknowledgementRetainsUploadAsync(new AttachmentLimits());

    private async Task AssertLostAcknowledgementRetainsUploadAsync(AttachmentLimits? limits)
    {
        await using var proxy = CreateProxy("INSERT INTO ", ConnectionDropPoint.AfterCommit);
        await using var proxiedDataSource = BuildProxiedDataSource(proxy.Port);
        var storage = CreateDeleteRecordingStorage();
        var store = CreateAttachmentStore(proxiedDataSource, storage, limits);

        await using var stream = new MemoryStream("committed add payload"u8.ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => store.UploadAsync(
            TestLayerId, TestFeatureId, "committed-add.txt", "text/plain", stream, "kept"));

        Assert.Equal(1, proxy.DropCount);
        var committed = Assert.Single(await _attachmentStore.ListAsync(TestLayerId, TestFeatureId), a => a.Filename == "committed-add.txt");
        Assert.Empty(storage.AttemptedDeletes);

        await AssertRetainedAfterDueCleanupAsync(committed.Id, committed.StoragePath, "committed add payload");
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    public async Task ReplaceAsync_WhenCommitAcknowledgementIsLost_RetainsCommittedReplacementObject()
    {
        var original = await CreateTestAttachment("original-before-lost-ack.txt");
        await using var proxy = CreateProxy("SET filename = ", ConnectionDropPoint.AfterCommit);
        await using var proxiedDataSource = BuildProxiedDataSource(proxy.Port);
        var storage = CreateDeleteRecordingStorage();
        var store = CreateAttachmentStore(proxiedDataSource, storage);

        await using var stream = new MemoryStream("committed replace payload"u8.ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => store.ReplaceAsync(
            TestLayerId, TestFeatureId, original.Id, "replaced-after-lost-ack.txt", "text/plain", stream, "updated"));

        Assert.Equal(1, proxy.DropCount);
        var committed = await _attachmentStore.GetAsync(TestLayerId, TestFeatureId, original.Id);
        Assert.NotNull(committed);
        Assert.Equal("replaced-after-lost-ack.txt", committed.Value.Filename);
        Assert.NotEqual(original.StoragePath, committed.Value.StoragePath);
        Assert.Empty(storage.AttemptedDeletes);

        Assert.Equal(1L, await CountQueuedCleanupAsync(original.StoragePath));
        await AssertRetainedAfterDueCleanupAsync(original.Id, committed.Value.StoragePath, "committed replace payload");
        Assert.False(await _fileStorage.ExistsAsync(original.StoragePath));
    }

    [IntegrationTest]
    [Operation(Operations.DeleteAttachments)]
    public async Task DeleteAsync_WhenCommitAcknowledgementIsLost_MaintenanceRemovesTheObject()
    {
        var attachment = await CreateTestAttachment("deleted-before-lost-ack.txt");
        await using var proxy = CreateProxy("DELETE FROM ", ConnectionDropPoint.AfterCommit);
        await using var proxiedDataSource = BuildProxiedDataSource(proxy.Port);
        var store = CreateAttachmentStore(proxiedDataSource, CreateDeleteRecordingStorage());

        await Assert.ThrowsAnyAsync<Exception>(() => store.DeleteAsync(TestLayerId, TestFeatureId, attachment.Id));

        Assert.Equal(1, proxy.DropCount);
        Assert.Null(await _attachmentStore.GetAsync(TestLayerId, TestFeatureId, attachment.Id));
        Assert.Equal(1L, await CountQueuedCleanupAsync(attachment.StoragePath));
        await RunMaintenanceAsync();
        Assert.False(await _fileStorage.ExistsAsync(attachment.StoragePath));
        Assert.Equal(0L, await CountQueuedCleanupAsync(attachment.StoragePath));
    }

    [IntegrationTest]
    [Operation(Operations.DeleteAttachments)]
    public async Task ReplaceAndDelete_WhenStorageDeletesSucceed_LeaveNothingQueued()
    {
        var original = await CreateTestAttachment("replaced-then-deleted.txt");
        await using var stream = new MemoryStream("replacement"u8.ToArray());
        var replaced = await _attachmentStore.ReplaceAsync(
            TestLayerId, TestFeatureId, original.Id, "replacement.txt", "text/plain", stream, null);

        Assert.True(await _attachmentStore.DeleteAsync(TestLayerId, TestFeatureId, original.Id));

        Assert.Equal(0L, await CountQueuedCleanupAsync(original.StoragePath));
        Assert.Equal(0L, await CountQueuedCleanupAsync(replaced.StoragePath));
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    public async Task ReplaceAsync_WhenConnectionDropsBeforeWriteCommits_RetainsObjectOfLateCommit()
    {
        var original = await CreateTestAttachment("original-before-late-commit.txt");
        await using var blocker = await _database.DataSource.OpenConnectionAsync();
        await using var rowLock = await blocker.BeginTransactionAsync();
        await using (var lockRow = new NpgsqlCommand(
            $"SELECT id FROM \"{_schemaName}\".attachments WHERE id = $1 FOR UPDATE", blocker, rowLock))
        {
            lockRow.Parameters.AddWithValue(original.Id);
            await lockRow.ExecuteScalarAsync();
        }

        await using var proxy = CreateProxy("SET filename = ", ConnectionDropPoint.WhileWriteIsInProgress);
        await using var proxiedDataSource = BuildProxiedDataSource(proxy.Port);
        var storage = CreateDeleteRecordingStorage();
        var store = CreateAttachmentStore(proxiedDataSource, storage);

        await using var stream = new MemoryStream("late commit payload"u8.ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => store.ReplaceAsync(
            TestLayerId, TestFeatureId, original.Id, "late-commit.txt", "text/plain", stream));

        Assert.Equal(1, proxy.DropCount);
        var stillUncommitted = await _attachmentStore.GetAsync(TestLayerId, TestFeatureId, original.Id);
        Assert.Equal(original.StoragePath, stillUncommitted?.StoragePath);
        await RunMaintenanceAsync();
        Assert.Empty(storage.AttemptedDeletes);

        await rowLock.RollbackAsync();
        var committed = await WaitForFilenameAsync(original.Id, "late-commit.txt");
        await AssertRetainedAfterDueCleanupAsync(original.Id, committed.StoragePath, "late commit payload");
    }

    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    public async Task UploadImportedAsync_WhenConnectionDropsDuringWrite_DefersObjectDeletionToMaintenance()
    {
        await using var proxy = CreateProxy("import_generation = EXCLUDED", ConnectionDropPoint.WhileWriteIsInProgress);
        await using var proxiedDataSource = BuildProxiedDataSource(proxy.Port);
        var storage = CreateDeleteRecordingStorage();
        var store = CreateAttachmentStore(proxiedDataSource, storage);
        var objectsBefore = await ListStoredObjectIdsAsync();

        await using var stream = new MemoryStream("abandoned import payload"u8.ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => store.UploadImportedAsync(
            TestLayerId, TestFeatureId, "fixture-source", 7, 8, Guid.NewGuid(),
            "abandoned-import.txt", "text/plain", stream, null, CancellationToken.None));

        Assert.Equal(1, proxy.DropCount);
        Assert.Empty(storage.AttemptedDeletes);
        var abandoned = Assert.Single((await ListStoredObjectIdsAsync()).Except(objectsBefore));

        await MakeQueuedCleanupDueAsync(abandoned);
        await RunMaintenanceAsync();

        Assert.False(await _fileStorage.ExistsAsync(abandoned));
        Assert.Equal(0L, await CountQueuedCleanupAsync(abandoned));
    }

    private DeleteFailingFileStorage CreateDeleteRecordingStorage()
        => new(_fileStorage, (fileId, ct) => _fileStorage.DeleteAsync(fileId, ct));

    private PostgresAttachmentStore CreateAttachmentStore(
        NpgsqlDataSource dataSource, ICloudFileStorage storage, AttachmentLimits? limits = null) => new(
        new TestDatabaseConnectionProvider(dataSource),
        storage,
        NullLogger<PostgresAttachmentStore>.Instance,
        _schemaName,
        attachmentLimits: limits,
        migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!,
        schemaOptions: new AttachmentStoreSchemaOptions(null, _schemaName));

    private Task RunMaintenanceAsync() => new PostgresAttachmentMaintenance(
        new TestDatabaseConnectionProvider(_database.DataSource), _schemaName, _attachmentStore).RunOnceAsync();

    private async Task AssertRetainedAfterDueCleanupAsync(long attachmentId, string storagePath, string expectedText)
    {
        await MakeQueuedCleanupDueAsync(storagePath);
        await RunMaintenanceAsync();

        Assert.Equal(0L, await CountQueuedCleanupAsync(storagePath));
        var downloaded = await _attachmentStore.DownloadAsync(TestLayerId, TestFeatureId, attachmentId);
        Assert.NotNull(downloaded);
        await using var content = downloaded.Value.Content;
        using var reader = new StreamReader(content);
        Assert.Equal(expectedText, await reader.ReadToEndAsync());
    }

    private async Task MakeQueuedCleanupDueAsync(string storagePath)
    {
        await using var makeDue = _database.DataSource.CreateCommand($"""
            UPDATE "{_schemaName}".attachment_cleanup_retries r
            SET next_attempt_at = clock_timestamp() - interval '1 second'
            FROM "{_schemaName}".import_attachment_cleanup c
            WHERE c.storage_path = $1 AND r.storage_path = c.storage_path
              AND r.next_attempt_at > clock_timestamp() + interval '1 minute'
            """);
        makeDue.Parameters.AddWithValue(storagePath);
        Assert.Equal(1, await makeDue.ExecuteNonQueryAsync());
    }

    private async Task<long> CountQueuedCleanupAsync(string storagePath)
    {
        await using var count = _database.DataSource.CreateCommand(
            $"SELECT count(*) FROM \"{_schemaName}\".import_attachment_cleanup WHERE storage_path = $1");
        count.Parameters.AddWithValue(storagePath);
        return Assert.IsType<long>(await count.ExecuteScalarAsync());
    }

    private async Task<Attachment> WaitForFilenameAsync(long attachmentId, string filename)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var current = await _attachmentStore.GetAsync(TestLayerId, TestFeatureId, attachmentId, timeout.Token);
            if (current?.Filename == filename)
            {
                return current.Value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private LostCommitAckPostgresProxy CreateProxy(string triggerSqlSubstring, ConnectionDropPoint dropPoint)
        => new(new NpgsqlConnectionStringBuilder(_database.ConnectionString), triggerSqlSubstring, dropPoint);

    private NpgsqlDataSource BuildProxiedDataSource(int proxyPort)
    {
        var builder = new NpgsqlConnectionStringBuilder(_database.ConnectionString)
        {
            Host = IPAddress.Loopback.ToString(),
            Port = proxyPort,
            SslMode = Npgsql.SslMode.Disable,
            Pooling = false
        };
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }
}
