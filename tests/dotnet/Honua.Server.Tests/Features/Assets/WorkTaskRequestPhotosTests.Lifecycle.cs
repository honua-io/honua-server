// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Server.Features.Tasks;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.Assets;

public sealed partial class WorkTaskRequestPhotosTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("POST /api/v1/tasks")]
    public async Task StageAndCreate_InvalidContentPendingExpiredOrMixedPhotos_PreventTaskCreation()
    {
        using var crew = CrewClient("crew-a");
        var assetId = _assets[0].AssetId;
        var taskId = Guid.NewGuid();

        var spoofed = await StagePhotoAsync(crew, (taskId, Guid.NewGuid()),
            (assetId, "bad.jpg", "image/jpeg", System.Text.Encoding.UTF8.GetBytes("not an image")));
        var wrongSize = await StagePhotoWithOverridesAsync(crew, (taskId, Guid.NewGuid()),
            ((assetId, "bad.jpg", "image/jpeg", SampleJpegA), (SampleJpegA.Length + 5, null)));
        var wrongHash = await StagePhotoWithOverridesAsync(crew, (taskId, Guid.NewGuid()),
            ((assetId, "bad.jpg", "image/jpeg", SampleJpegA), (null, new string('a', 64))));
        spoofed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongSize.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongHash.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AssetTestData.CountAsync(_fixture, "work_task_request_photos")).Should().Be(0);

        var readyId = Guid.NewGuid();
        (await StagePhotoAsync(crew, (taskId, readyId), (assetId, "good.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var crewOwner = (string)(await AssetTestData.ScalarAsync(_fixture,
            $"SELECT owner_subject FROM honua.work_task_request_photos WHERE photo_id = '{readyId}'"))!;
        var pendingId = await InsertPhotoRowAsync(taskId, (assetId, "pending", crewOwner, PhotoExpiry.Future));
        var expiredId = await InsertPhotoRowAsync(taskId, (assetId, "ready", crewOwner, PhotoExpiry.Past));

        (await PostCreateAsync(crew, AssetRequest(taskId, assetId, [Guid.NewGuid()]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostCreateAsync(crew, AssetRequest(taskId, assetId, [readyId, pendingId]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostCreateAsync(crew, AssetRequest(taskId, assetId, [expiredId]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(0);
        (await AssetTestData.ScalarAsync(_fixture,
            $"SELECT status FROM honua.work_task_request_photos WHERE photo_id = '{readyId}'")).Should().Be("ready");

        var metadataOnly = await PostCreateAsync(crew, AssetRequest(Guid.NewGuid(), assetId, photoIds: null));
        metadataOnly.StatusCode.Should().Be(HttpStatusCode.Created);
        (await AssetTestData.ReadJsonAsync(metadataOnly))["task"]!.AsObject().ContainsKey("requestPhotos").Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    public async Task StagePhoto_PendingRecoveryAndPerRequestAndAggregateQuotas_AreEnforced()
    {
        using var crew = CrewClient("crew-quota");
        var assetId = _assets[0].AssetId;
        var taskId = Guid.NewGuid();

        // Stage first photo to observe canonical principal identity, then recover a pending upload on exact retry.
        var seedId = Guid.NewGuid();
        (await StagePhotoAsync(crew, (taskId, seedId), (assetId, "seed.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var crewOwner = (string)(await AssetTestData.ScalarAsync(_fixture,
            $"SELECT owner_subject FROM honua.work_task_request_photos WHERE photo_id = '{seedId}'"))!;

        var recoveredId = Guid.NewGuid();
        await InsertPhotoRowAsync(taskId, (assetId, "pending", crewOwner, PhotoExpiry.Future),
            (recoveredId, "recover.jpg", "image/jpeg", SampleJpegA));
        await PreloadBlobAsync((taskId, recoveredId), ("recover.jpg", "image/jpeg", SampleJpegA));
        var recovered = await StagePhotoAsync(crew, (taskId, recoveredId), (assetId, "recover.jpg", "image/jpeg", SampleJpegA));
        recovered.StatusCode.Should().Be(HttpStatusCode.Created, await recovered.Content.ReadAsStringAsync());

        await StageBatchAsync(crew, (taskId, assetId), 3);
        (await StagePhotoAsync(crew, (taskId, Guid.NewGuid()), (assetId, "p6.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        for (var batch = 0; batch < 3; batch++)
        {
            await StageBatchAsync(crew, (Guid.NewGuid(), assetId), 5);
        }

        (await StagePhotoAsync(crew, (Guid.NewGuid(), Guid.NewGuid()), (assetId, "over.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    private async Task PreloadBlobAsync((Guid TaskId, Guid PhotoId) ids, (string Filename, string ContentType, byte[] Bytes) file)
    {
        using var scope = _fixture.Services.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<ICloudFileStorage>();
        await using var stream = new MemoryStream(file.Bytes, writable: false);
        var uploaded = await storage.UploadIfMatchAsync(new FileUploadRequest
        {
            Content = stream,
            FileName = file.Filename,
            ContentType = file.ContentType,
            SizeBytes = file.Bytes.Length,
            ObjectKeyOverride = $"task-request-photos/{ids.TaskId:D}/{ids.PhotoId:D}",
            EnableChunkedUpload = false,
        }, null);
        uploaded.Success.Should().BeTrue();
    }

    private async Task StageBatchAsync(HttpClient crew, (Guid TaskId, string AssetId) target, int count)
    {
        for (var index = 0; index < count; index++)
        {
            (await StagePhotoAsync(crew, (target.TaskId, Guid.NewGuid()), (target.AssetId, $"p{index}.jpg", "image/jpeg", SampleJpegA)))
                .StatusCode.Should().Be(HttpStatusCode.Created);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}/content")]
    public async Task Cleanup_ReclaimsExpiredUnclaimedOnlyAndCommittedEvidenceRemainsReadableAfterExpiry()
    {
        using var crew = CrewClient("crew-cleanup");
        var assetId = _assets[0].AssetId;
        var committedTask = Guid.NewGuid();
        var committedPhoto = Guid.NewGuid();
        var expiredTask = Guid.NewGuid();
        var expiredPhoto = Guid.NewGuid();

        (await StagePhotoAsync(crew, (committedTask, committedPhoto), (assetId, "keep.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await PostCreateAsync(crew, AssetRequest(committedTask, assetId, [committedPhoto])))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        (await StagePhotoAsync(crew, (expiredTask, expiredPhoto), (assetId, "drop.png", "image/png", SamplePng)))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        // Move both photos past staging expiry (and cleanup_after) without disabling immutability triggers.
        await AssetTestData.ExecuteAsync(_fixture, """
            ALTER TABLE honua.work_task_request_photos DISABLE TRIGGER USER;
            UPDATE honua.work_task_request_photos
            SET expires_at = now() - interval '2 hours', cleanup_after = now() - interval '1 hour';
            ALTER TABLE honua.work_task_request_photos ENABLE TRIGGER USER;
            """);

        using var scope = _fixture.Services.CreateScope();
        var photoStore = scope.ServiceProvider.GetRequiredService<IWorkTaskRequestPhotoStore>();
        var storage = scope.ServiceProvider.GetRequiredService<ICloudFileStorage>();
        var cleanup = new WorkTaskRequestPhotoCleanup(photoStore, storage);

        (await cleanup.RunAsync(CancellationToken.None)).Should().Be(1);
        await AssertExpiredPhotoTombstonedAsync(photoStore, storage, (expiredTask, expiredPhoto));
        await AssertCommittedPhotoSurvivedExpiryAsync(crew, storage, (committedTask, committedPhoto));
    }

    private async Task AssertExpiredPhotoTombstonedAsync(
        IWorkTaskRequestPhotoStore photoStore,
        ICloudFileStorage storage,
        (Guid TaskId, Guid PhotoId) expired)
    {
        (await storage.ExistsAsync($"task-request-photos/{expired.TaskId:D}/{expired.PhotoId:D}")).Should().BeFalse();
        (await AssetTestData.ScalarAsync(_fixture,
            $"SELECT status FROM honua.work_task_request_photos WHERE photo_id = '{expired.PhotoId}'")).Should().Be("expired");
        (await AssetTestData.ScalarAsync(_fixture,
            $"SELECT cleaned_at IS NOT NULL FROM honua.work_task_request_photos WHERE photo_id = '{expired.PhotoId}'")).Should().Be(true);
        (await photoStore.MarkReadyAsync(expired.PhotoId)).Should().BeNull();
        var delete = async () => await AssetTestData.ExecuteAsync(_fixture,
            $"DELETE FROM honua.work_task_request_photos WHERE photo_id = '{expired.PhotoId}'");
        await delete.Should().ThrowAsync<PostgresException>();
    }

    private async Task AssertCommittedPhotoSurvivedExpiryAsync(
        HttpClient crew,
        ICloudFileStorage storage,
        (Guid TaskId, Guid PhotoId) committed)
    {
        (await storage.ExistsAsync($"task-request-photos/{committed.TaskId:D}/{committed.PhotoId:D}")).Should().BeTrue();
        var download = await crew.GetAsync($"{TasksPath}/{committed.TaskId}/request-photos/{committed.PhotoId}/content");
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        (await download.Content.ReadAsByteArrayAsync()).Should().Equal(SampleJpegA);
        var mutate = async () => await AssetTestData.ExecuteAsync(_fixture,
            $"UPDATE honua.work_task_request_photos SET status = 'expired', claimed_task_id = NULL, claimed_at = NULL, claim_order = NULL WHERE photo_id = '{committed.PhotoId}'");
        await mutate.Should().ThrowAsync<PostgresException>();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/tasks")]
    public async Task CleanupAndClaimRace_CleanupWinsRowLock_CreateRejectsCleanlyWithoutWrites()
    {
        using var crew = CrewClient("crew-race");
        var assetId = _assets[0].AssetId;
        var taskId = Guid.NewGuid();
        var photoId = Guid.NewGuid();
        (await StagePhotoAsync(crew, (taskId, photoId), (assetId, "race.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        await using var cleaner = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var transaction = await cleaner.BeginTransactionAsync();
        await using (var expire = new NpgsqlCommand(
            "UPDATE honua.work_task_request_photos SET status = 'expired', cleanup_after = clock_timestamp() + interval '15 minutes' WHERE photo_id = @id",
            cleaner, transaction))
        {
            expire.Parameters.AddWithValue("id", photoId);
            (await expire.ExecuteNonQueryAsync()).Should().Be(1);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var createTask = PostCreateAsync(crew, AssetRequest(taskId, assetId, [photoId]));
        await WaitForDatabaseBlockAsync(cleaner.ProcessID, timeout.Token);
        await transaction.CommitAsync();

        var response = await createTask;
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(0);
        (await AssetTestData.CountAsync(_fixture, "work_task_history")).Should().Be(0);
        (await TaskReceiptCountAsync()).Should().Be(0);
        (await AssetTestData.ScalarAsync(_fixture,
            $"SELECT status FROM honua.work_task_request_photos WHERE photo_id = '{photoId}'")).Should().Be("expired");
    }

    private enum PhotoExpiry
    {
        Future,
        Past,
    }

    private async Task<Guid> InsertPhotoRowAsync(
        Guid taskId,
        (string AssetId, string Status, string Owner, PhotoExpiry Expiry) spec,
        (Guid PhotoId, string Filename, string ContentType, byte[] Bytes)? custom = null)
    {
        var id = custom?.PhotoId ?? Guid.NewGuid();
        var filename = custom?.Filename ?? "staged.jpg";
        var contentType = custom?.ContentType ?? "image/jpeg";
        var bytes = custom?.Bytes ?? SampleJpegA;
        var expires = spec.Expiry == PhotoExpiry.Past ? "now() - interval '5 minutes'" : "now() + interval '1 hour'";
        await AssetTestData.ExecuteAsync(_fixture, $"""
            INSERT INTO honua.work_task_request_photos
                (photo_id, task_id, owner_subject, service_id, profile_id, asset_id,
                 filename, content_type, size_bytes, sha256, blob_key, status, expires_at)
            VALUES ('{id}', '{taskId}', '{spec.Owner}', '{_serviceId}', '{_profileId}', '{spec.AssetId}',
                    '{filename}', '{contentType}', {bytes.Length}, '{Sha256(bytes)}',
                    'task-request-photos/{taskId:D}/{id:D}', '{spec.Status}', {expires});
            """);
        return id;
    }

    private async Task<int> WaitForDatabaseBlockAsync(int blockerPid, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
            await using var query = new NpgsqlCommand(
                "SELECT pid FROM pg_stat_activity WHERE @blocker = ANY(pg_blocking_pids(pid)) LIMIT 1",
                connection);
            query.Parameters.AddWithValue("blocker", blockerPid);
            if (await query.ExecuteScalarAsync(cancellationToken) is int blockedPid)
            {
                return blockedPid;
            }

            await Task.Delay(25, cancellationToken);
        }

        throw new TimeoutException("Expected database query to block on the active transaction lock.");
    }
}
