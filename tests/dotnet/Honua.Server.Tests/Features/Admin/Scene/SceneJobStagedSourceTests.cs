// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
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
        var services = new ServiceCollection().AddSingleton(_admission).AddScoped<SceneJobBudget>().BuildServiceProvider();
        _coordinator = new SceneJobCoordinator(
            services.GetRequiredService<IServiceScopeFactory>(), lifetime, _admission, NullLogger<SceneJobCoordinator>.Instance);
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
        _coordinator.Submit(occupied, _submission, async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Published();
        });
        while (_coordinator.ListJobs(status: "running").Count == 0)
        {
            await Task.Delay(10);
        }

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

    private async Task<SceneJobSnapshot> SubmitHoldingAsync(Func<IServiceProvider, CancellationToken, Task<SceneJobExecutionResult>> work)
    {
        var lease = await _admission.AdmitAsync(new SceneJobSource(SceneSourceKind.Archive, 0), default);
        lease.HoldSource(await _leases.HoldAsync());
        return _coordinator.Submit(lease, _submission, work);
    }

    private static SceneJobExecutionResult Published() => new("scene", null, null, null, []);
}
