// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Scene;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.Server.Tests.Features.StagedUploads;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin.Scene;

// However a queued job ends, the staged upload it held is released.
[Collection("Unit")]
public sealed class SceneJobStagedSourceTests : IDisposable
{
    private static readonly SceneJobSubmission _submission = new()
    {
        SourceKind = SceneSourceKind.Archive,
        RequestedSceneId = "scene",
        DisplayName = null,
        BaseUrl = "https://example.test",
    };

    private readonly RecordingArtifactLeases _leases = new([1, 2, 3]);
    private readonly RecordingSceneJobLedger _ledger = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly SceneJobAdmissionControl _admission;
    private readonly SceneJobCoordinator _coordinator;

    public SceneJobStagedSourceTests()
    {
        _admission = SceneJobTestSupport.CreateControl(new SceneBudgetOptions { MaxRunningJobs = 1 }, _ledger);
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        var services = new ServiceCollection().AddSingleton(_admission).AddScoped<SceneJobBudget>()
            .AddScoped<ISchemaContext, SchemaContext>().BuildServiceProvider();
        _coordinator = new SceneJobCoordinator(new SceneJobCoordinatorDependencies
        {
            ScopeFactory = services.GetRequiredService<IServiceScopeFactory>(),
            Lifetime = lifetime,
            Admission = _admission,
            Logger = NullLogger<SceneJobCoordinator>.Instance,
        });
    }

    public void Dispose()
    {
        _coordinator.Dispose();
        _stopping.Dispose();
    }

    [UnitTest]
    public async Task Submit_JobSucceeds_HoldsTheUploadUntilItEnds()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await SubmitHoldingAsync(async (_, token) =>
        {
            await finish.Task.WaitAsync(token);
            return Published();
        });
        _leases.Calls.Should().NotContain("release job-1");

        finish.SetResult();
        await _leases.Released;

        _coordinator.GetJob(job.JobId)!.Status.Should().Be("succeeded");
    }

    [UnitTest]
    public async Task Submit_JobFails_ReleasesTheUpload()
    {
        var job = await SubmitHoldingAsync((_, _) => throw new InvalidOperationException("broken"));

        await _leases.Released;

        _coordinator.GetJob(job.JobId)!.Status.Should().Be("failed");
    }

    [UnitTest]
    public async Task Submit_CancelledWhileRunning_ReleasesTheUpload()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await SubmitHoldingAsync(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Published();
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await _stopping.CancelAsync();
        await _leases.Released;

        _coordinator.GetJob(job.JobId)!.Status.Should().Be("cancelled");
    }

    [UnitTest]
    public async Task Submit_CancelledWhileQueued_ReleasesTheUploadWithoutRunning()
    {
        var occupied = await _admission.AdmitAsync(new SceneJobSource(SceneSourceKind.Archive, 0), default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Ignores cancellation, so its slot stays taken while the queued job is cancelled.
        _coordinator.Submit(occupied, _submission, async (_, _) =>
        {
            started.SetResult();
            await finish.Task;
            return Published();
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var hasRun = false;
        var job = await SubmitHoldingAsync((_, _) =>
        {
            hasRun = true;
            return Task.FromResult(Published());
        });
        await _stopping.CancelAsync();
        await _leases.Released;

        hasRun.Should().BeFalse();
        _coordinator.GetJob(job.JobId)!.Status.Should().Be("cancelled");
        finish.SetResult();
    }

    [UnitTest]
    public async Task RunAsync_LeaseTakenAwayWhileTheSceneIsBuilt_StopsTheBuildAndCloses()
    {
        _leases.RenewalFailure = new StagedUploadException(StagedUploadFailure.LeaseNotHeld, "gone");
        var budget = await AdmitHoldingAsync();

        await ShouldLoseTheLeaseAsync(() => budget.RunAsync(
            new SceneJobSource(SceneSourceKind.Archive, 3), (_, token) => WaitForeverAsync(token), default));

        await _leases.Released;
        _ledger.Closures.Should().ContainSingle();
    }

    [UnitTest]
    public async Task Submit_LeaseTakenAway_FailsTheJobWithTheUploadCode()
    {
        var job = await SubmitHoldingAsync((_, _) => throw new StagedUploadException(StagedUploadFailure.LeaseNotHeld, "gone"));

        await _leases.Released;

        var ended = _coordinator.GetJob(job.JobId)!;
        (ended.Status, ended.ErrorCode).Should().Be(("failed", "upload.lease_not_held"));
    }

    [UnitTest]
    public async Task PrepareAsync_LeaseTakenAwayWhileTheSourceIsRead_StopsReading()
    {
        _leases.RenewalFailure = new StagedUploadException(StagedUploadFailure.LeaseNotHeld, "gone");
        var budget = await AdmitHoldingAsync();

        await ShouldLoseTheLeaseAsync(() => budget.PrepareAsync(WaitForeverAsync, default));

        await budget.ReleaseUnstartedAsync(SceneJobOutcome.Failed);
        await _leases.Released;
    }

    [UnitTest]
    public async Task ReserveCapacity_AfterTheUploadIsHeld_RecordsOnlyItsReference()
    {
        var lease = await _admission.AdmitAsync(new SceneJobSource(SceneSourceKind.Archive, 0), default);
        lease.HoldSource(await _leases.HoldAsync());

        await lease.RenewAsync(new SceneJobSource(SceneSourceKind.Archive, 3), default);
        await lease.CloseAsync(SceneJobOutcome.Failed);

        _ledger.Reservations.Select(reservation => (reservation.SourceBytes, reservation.SourceReference)).Should().Equal(
            (0, null), (3, RecordingArtifactLeases.Claim.Reference));
    }

    [UnitTest]
    public async Task Submit_LimitReachedBeforeTheBuild_IsRecordedAsALimit()
    {
        var job = await SubmitHoldingAsync((services, _) => throw services.GetRequiredService<SceneJobBudget>()
            .RefuseSource(SceneSourceKind.Archive, maximum: 1, requested: 2));

        await _leases.Released;

        _coordinator.GetJob(job.JobId)!.Limit.Should().NotBeNull();
        _ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.LimitExceeded);
    }

    [UnitTest]
    public async Task Submit_FromARequest_RunsWithoutTheRequestsAmbientState()
    {
        var ambient = new AsyncLocal<string?> { Value = "request" };
        string? seen = "not run";

        await SubmitHoldingAsync((_, _) =>
        {
            seen = ambient.Value;
            return Task.FromResult(Published());
        });
        await _leases.Released;

        seen.Should().BeNull();
    }

    [UnitTest]
    public async Task Submit_FromARequestWithItsOwnSchema_RunsInThatSchema()
    {
        string? seen = null;
        new SchemaContext().CurrentSchema = "county";

        await SubmitHoldingAsync((services, _) =>
        {
            seen = services.GetRequiredService<ISchemaContext>().CurrentSchema;
            return Task.FromResult(Published());
        });
        await _leases.Released;

        seen.Should().Be("county");
    }

    [UnitTest]
    public async Task ReadInJobAsync_AfterAWaitLongerThanThePreparationLimit_GivesTheJobItsFullTime()
    {
        var limits = new SceneBudgetOptions { MaxPreparationDuration = TimeSpan.FromSeconds(1) };
        var budget = SceneJobTestSupport.CreateBudget(limits, _ledger);
        await budget.AdmitAsync(new SceneJobSource(SceneSourceKind.Archive, 0), default);
        await using var held = await _leases.HoldAsync();
        await Task.Delay(limits.MaxPreparationDuration * 1.5);
        budget.Admitted.PreparationTimeLeft.Should().Be(TimeSpan.Zero);

        var content = await new SceneIngestSource(held, NullLogger.Instance).ReadInJobAsync(budget, default);

        content.Should().Equal(1, 2, 3);
        budget.Admitted.PreparationTimeLeft.Should().BePositive();
        await budget.ReleaseUnstartedAsync(SceneJobOutcome.Cancelled);
    }

    private async Task<SceneJobBudget> AdmitHoldingAsync()
    {
        var budget = new SceneJobBudget(_admission);
        await budget.AdmitAsync(new SceneJobSource(SceneSourceKind.Archive, 0), default);
        budget.Admitted.HoldSource(await _leases.NewHolds(TimeSpan.FromMilliseconds(300)).HoldAsync(RecordingArtifactLeases.Claim, default));
        return budget;
    }

    private static async Task<bool> WaitForeverAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    private static async Task ShouldLoseTheLeaseAsync(Func<Task> work)
        => (await Assert.ThrowsAsync<StagedUploadException>(() => work().WaitAsync(TimeSpan.FromSeconds(10)))).Failure
            .Should().Be(StagedUploadFailure.LeaseNotHeld);

    private async Task<SceneJobSnapshot> SubmitHoldingAsync(Func<IServiceProvider, CancellationToken, Task<SceneJobExecutionResult>> work)
    {
        var lease = await _admission.AdmitAsync(new SceneJobSource(SceneSourceKind.Archive, 0), default);
        lease.HoldSource(await _leases.HoldAsync());
        return _coordinator.Submit(lease, _submission, work);
    }

    private static SceneJobExecutionResult Published() => new("scene", null, null, null, []);
}
