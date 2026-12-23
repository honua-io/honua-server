// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneAssetStorageUploaderTests : IDisposable
{
    private readonly string _stagingDir = Path.Join(Path.GetTempPath(), $"honua-upload-{Guid.NewGuid():N}");

    public SceneAssetStorageUploaderTests()
    {
        Directory.CreateDirectory(_stagingDir);
        File.WriteAllText(Path.Join(_stagingDir, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
    }

    public void Dispose() => Directory.Delete(_stagingDir, recursive: true);

    [UnitTest]
    public async Task UploadTreeAsync_AccessDenied_IsAnUnwritableAssetStoreNotARetryableFailure()
    {
        var storage = new InMemoryCloudFileStorage
        {
            UploadFailure = UploadResult.CreateFailure("File upload failed.") with { IsAccessDenied = true }
        };

        var act = () => UploadAsync(storage, "denied", SceneJobTestSupport.AdmitAsync());

        var failure = await act.Should().ThrowAsync<SceneOutputUnwritableException>();
        failure.Which.Code.Should().Be(SceneGenerationErrorCodes.AssetStoreUnwritable);
        failure.Which.Message.Should().Be(SceneOutputUnwritableException.ObjectStoreOperatorMessage);
    }

    [UnitTest]
    public async Task UploadTreeAsync_OtherFailure_StaysAnOrdinaryFailure()
    {
        var storage = new InMemoryCloudFileStorage { UploadFailure = UploadResult.CreateFailure("File upload failed.") };

        var act = () => UploadAsync(storage, "transient", SceneJobTestSupport.AdmitAsync());

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Should().NotBeOfType<SceneOutputUnwritableException>();
    }

    [UnitTest]
    public async Task UploadTreeAsync_OutputOverBudget_UploadsNothing()
    {
        var storage = new InMemoryCloudFileStorage();
        var ledger = new RecordingSceneJobLedger();

        var act = () => UploadAsync(
            storage, "large", SceneJobTestSupport.AdmitAsync(new SceneBudgetOptions { MaxOutputBytes = 1 }, ledger));

        (await act.Should().ThrowAsync<SceneLimitExceededException>())
            .Which.Diagnostic.Limit.Should().Be(SceneLimit.OutputBytes);
        storage.Keys.Should().BeEmpty();
        ledger.Outputs.Should().BeEmpty();
    }

    [UnitTest]
    public async Task UploadTreeAsync_DeploymentStorageFull_UploadsNothing()
    {
        var storage = new InMemoryCloudFileStorage();
        var ledger = new RecordingSceneJobLedger
        {
            OutputRefusal = new SceneLimitDiagnostic(SceneLimit.StoredBytes, Maximum: 10, Requested: 27)
        };

        var act = () => UploadAsync(storage, "full", SceneJobTestSupport.AdmitAsync(ledger: ledger));

        (await act.Should().ThrowAsync<SceneLimitExceededException>())
            .Which.Diagnostic.Code.Should().Be(SceneGenerationErrorCodes.StorageExhausted);
        storage.Keys.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task UploadTreeAsync_CancelledBeforeTheManifest_ReportsWhetherTheObjectsAreGone(
        bool refuseDeletes, bool expectReclaimed)
    {
        using var cancellation = new CancellationTokenSource();
        var storage = new InMemoryCloudFileStorage { RefuseDeletes = refuseDeletes };
        var ledger = new RecordingSceneJobLedger();
        storage.BeforeUpload = request =>
        {
            if (request.FileName != "tileset.json")
            {
                cancellation.Cancel();
            }
        };
        var job = await SceneJobTestSupport.AdmitAsync(ledger: ledger);

        var act = () => UploadAsync(storage, "cancelled", Task.FromResult(job), cancellation.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        await job.CloseAsync(SceneJobOutcome.Cancelled);

        storage.Keys.Should().HaveCount(expectReclaimed ? 0 : 1);
        ledger.Closures.Should().ContainSingle().Which.OutputReclaimed.Should().Be(expectReclaimed);
    }

    [UnitTest]
    public async Task UploadTreeAsync_RollbackOfManyObjects_DeletesSeveralAtOnce()
    {
        AddTiles(count: 40);
        var running = 0;
        var mostRunning = 0;
        var gate = new object();
        var storage = new InMemoryCloudFileStorage
        {
            BeforeUpload = FailOnManifest,
            BeforeDelete = async _ =>
            {
                lock (gate)
                {
                    mostRunning = Math.Max(mostRunning, ++running);
                }

                await Task.Delay(20);
                lock (gate)
                {
                    running--;
                }
            }
        };
        var ledger = new RecordingSceneJobLedger();

        await FailUploadAndCloseAsync(storage, ledger);

        storage.Keys.Should().BeEmpty();
        mostRunning.Should().BeInRange(2, 16);
        ledger.Closures.Should().ContainSingle().Which.OutputReclaimed.Should().BeTrue();
    }

    [UnitTest]
    public async Task UploadTreeAsync_OneDeleteFails_CountsOnlyThatObjectAsRemaining()
    {
        AddTiles(count: 5);
        var storage = new InMemoryCloudFileStorage
        {
            BeforeUpload = FailOnManifest,
            BeforeDelete = key => key.EndsWith("tile_3.glb", StringComparison.Ordinal)
                ? throw new IOException("delete failed")
                : Task.CompletedTask
        };
        var ledger = new RecordingSceneJobLedger();

        await FailUploadAndCloseAsync(storage, ledger);

        storage.Keys.Should().ContainSingle();
        var closure = ledger.Closures.Should().ContainSingle().Subject;
        closure.OutputReclaimed.Should().BeFalse();
        closure.OutputRemaining.Should().Be(new SceneUsageTotal(Count: 1, Bytes: 4));
    }

    [UnitTheory]
    [InlineData(SceneJobOutcome.Failed)]
    [InlineData(SceneJobOutcome.Cancelled)]
    [InlineData(SceneJobOutcome.LimitExceeded)]
    public async Task CloseAsync_JobEndsUnpublishedAfterItsUpload_DeletesTheUploadedObjects(SceneJobOutcome outcome)
    {
        var storage = new InMemoryCloudFileStorage();
        var ledger = new RecordingSceneJobLedger();
        var job = await SceneJobTestSupport.AdmitAsync(ledger: ledger);
        await UploadAsync(storage, "registration-lost", Task.FromResult(job));
        storage.Keys.Should().NotBeEmpty();

        await job.CloseAsync(outcome);

        storage.Keys.Should().BeEmpty();
        ledger.Closures.Should().ContainSingle().Which.OutputReclaimed.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CloseAsync_FailedAfterUploadWithoutProofNoSceneServesIt_KeepsTheObjects(
        bool served, bool ledgerUnavailable)
    {
        var storage = new InMemoryCloudFileStorage();
        var ledger = new RecordingSceneJobLedger
        {
            OutputServed = served,
            ServedCheckFailure = ledgerUnavailable ? new TimeoutException("ledger down") : null,
        };
        var job = await SceneJobTestSupport.AdmitAsync(ledger: ledger);
        await UploadAsync(storage, "served", Task.FromResult(job));
        var uploaded = storage.Keys;

        await job.CloseAsync(SceneJobOutcome.Failed);

        storage.Keys.Should().BeEquivalentTo(uploaded);
        ledger.Closures.Should().ContainSingle().Which.OutputReclaimed.Should().BeFalse();
    }

    [UnitTest]
    public async Task CloseAsync_PublishedAfterUpload_KeepsTheObjects()
    {
        var storage = new InMemoryCloudFileStorage();
        var ledger = new RecordingSceneJobLedger();
        var job = await SceneJobTestSupport.AdmitAsync(ledger: ledger);
        await UploadAsync(storage, "published", Task.FromResult(job));
        var uploaded = storage.Keys;

        await job.CloseAsync(SceneJobOutcome.Published);

        storage.Keys.Should().BeEquivalentTo(uploaded);
        ledger.Closures.Should().ContainSingle().Which.OutputReclaimed.Should().BeFalse();
    }

    private void AddTiles(int count)
    {
        for (var i = 0; i < count; i++)
        {
            File.WriteAllText(Path.Join(_stagingDir, $"tile_{i}.glb"), new string('x', i + 1));
        }
    }

    private static void FailOnManifest(FileUploadRequest request)
    {
        if (request.FileName == "tileset.json")
        {
            throw new IOException("upload failed");
        }
    }

    private async Task FailUploadAndCloseAsync(InMemoryCloudFileStorage storage, RecordingSceneJobLedger ledger)
    {
        var job = await SceneJobTestSupport.AdmitAsync(ledger: ledger);
        await FluentActions.Awaiting(() => UploadAsync(storage, "rollback", Task.FromResult(job)))
            .Should().ThrowAsync<IOException>();
        await job.CloseAsync(SceneJobOutcome.Failed);
    }

    [UnitTest]
    public void LocalOutputFailure_KeepsItsOwnCode()
    {
        new SceneOutputUnwritableException(new IOException("disk full")).Code
            .Should().Be(SceneGenerationErrorCodes.OutputUnwritable);
    }

    private async Task<string?> UploadAsync(
        InMemoryCloudFileStorage storage,
        string sceneId,
        Task<SceneJobLease> admission,
        CancellationToken cancellationToken = default)
        => await SceneAssetStorageUploader.UploadTreeAsync(
            new SceneAssetUpload { Storage = storage, StagingDirectory = _stagingDir, OutputDirectory = $"/scenes/{sceneId}", SceneId = sceneId },
            await admission,
            cancellationToken);
}
