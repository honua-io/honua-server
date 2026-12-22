// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Geoprocessing;
using Honua.Server.Features.Orchestration;
using Honua.Server.Features.WorkflowPackages;
using Honua.Server.Tests.Features.Orchestration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.WorkflowPackages;

public sealed partial class WorkflowPackageSchedulePublicationTests
{
    [UnitTest]
    public async Task RunPublication_SameIdempotencyKey_ReturnsTheFirstRun()
    {
        var (service, runs) = await RunnableSchedulesAsync("pub-run", "pub-other");

        var first = await RunAsync(service, new("pub-run", Caller("ana"), "key-1"));
        var retry = await RunAsync(service, new("pub-run", Caller("ana"), "key-1"));

        Assert.Equal(first.WorkflowRunId, retry.WorkflowRunId);
        Assert.Single(runs.Snapshot);
    }

    [UnitTest]
    public async Task RunPublication_DifferentKeyCallerOrNoKey_EachStartsARun()
    {
        var (service, runs) = await RunnableSchedulesAsync("pub-run", "pub-other");

        await RunAsync(service, new("pub-run", Caller("ana"), "key-1"));
        await RunAsync(service, new("pub-run", Caller("ana"), "key-2"));
        await RunAsync(service, new("pub-run", Caller("ben"), "key-1"));
        await RunAsync(service, new("pub-run", Caller("ana"), null));
        await RunAsync(service, new("pub-run", Caller("ana"), null));

        Assert.Equal(5, runs.Snapshot.Count);
    }

    [UnitTest]
    public async Task RunPublication_KeyReusedForAnotherRequest_IsRefused()
    {
        var (service, runs) = await RunnableSchedulesAsync("pub-run", "pub-other");
        await RunAsync(service, new("pub-run", Caller("ana"), "key-1"));

        await Assert.ThrowsAsync<GeoprocessingIdempotencyConflictException>(
            () => RunAsync(service, new("pub-other", Caller("ana"), "key-1")));
        await Assert.ThrowsAsync<GeoprocessingIdempotencyConflictException>(
            () => RunAsync(service, new("pub-run", Caller("ana"), "key-1") { Parameters = { ["region"] = "east" } }));

        Assert.Single(runs.Snapshot);
    }

    [UnitTest]
    public async Task RunPublication_CallerWithoutADurableIdentity_CannotReplayAKey()
    {
        var (service, runs) = await RunnableSchedulesAsync("pub-run", "pub-other");
        await RunAsync(service, new("pub-run", Author(), "key-1"));

        await Assert.ThrowsAsync<GeoprocessingIdempotencyConflictException>(
            () => RunAsync(service, new("pub-run", Author(), "key-1")));

        Assert.Single(runs.Snapshot);
    }

    [UnitTest]
    public async Task SetPublicationStatus_ServerStoppedBeforeTheScheduleWasStored_RefusesToActivateAndShowsDisabled()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);
        await harness.Service.PublishVersionAsync(
            version.PackageId, version.Version,
            ScheduleRequest("pub-cut", enabled: true, scheduleEnabled: true, cron: "0 * * * *"),
            Author(), CancellationToken.None);
        await harness.Definitions.DeleteAsync(
            WorkflowPackageService.ScheduleWorkflowDefinitionId(version.PackageId, version.Version, "pub-cut"));

        var refused = await Assert.ThrowsAsync<WorkflowPublicationScheduleMissingException>(
            () => harness.Service.SetPublicationStatusAsync("pub-cut", WorkflowPublicationStatus.Active, CancellationToken.None));

        Assert.Contains("publish the workflow again", refused.Message, StringComparison.Ordinal);
        Assert.Equal(WorkflowPublicationStatus.Disabled, (await harness.Packages.GetPublicationAsync("pub-cut"))!.Status);
        Assert.NotNull(await harness.Service.DeletePublicationAsync("pub-cut", CancellationToken.None));
    }

    [UnitTest]
    public async Task SetPublicationStatus_OverlapsAPublishAndAnotherActivation_StatusAndScheduleStayActive()
    {
        var packages = new InMemoryWorkflowPackageStore();
        var inner = new FakeWorkflowDefinitionStore();
        var (publishStore, activationRead) = (new Pause(), new Pause());
        var definitions = new HookedDefinitionStore(
            inner, (call, _, _) => call == 1 ? publishStore.ReachAsync() : Task.CompletedTask);
        var version = await PublishableVersionAsync(CreateService(packages, definitions), packages);

        var publish = CreateService(packages, definitions).PublishVersionAsync(
            version.PackageId, version.Version,
            ScheduleRequest("pub-overlap", enabled: true, scheduleEnabled: true, cron: "0 * * * *"),
            Author(), CancellationToken.None);
        await publishStore.Reached;
        inner.AfterMissedRead = activationRead.ReachAsync;
        var activation = ActivateAsync();
        // An activation that has to wait for the publish never gets there.
        await activationRead.Reached.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        publishStore.Resume();
        await publish;
        await ActivateAsync();
        activationRead.Resume();
        await activation;

        Assert.Equal(WorkflowPublicationStatus.Active, (await packages.GetPublicationAsync("pub-overlap"))!.Status);
        Assert.Single(await definitions.ListScheduledAsync());

        Task<WorkflowPublication?> ActivateAsync() => CreateService(packages, definitions)
            .SetPublicationStatusAsync("pub-overlap", WorkflowPublicationStatus.Active, CancellationToken.None);
    }

    [UnitTest]
    public async Task SetPublicationStatus_IdPublishedAgainFromAnotherPackageWhileWaiting_IsRefused()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);
        var original = await harness.Service.PublishVersionAsync(
            version.PackageId, version.Version,
            ScheduleRequest("pub-moved", enabled: true, scheduleEnabled: true, cron: "0 * * * *"),
            Author(), CancellationToken.None);
        Task<WorkflowPublication?> disabling;
        await using (await harness.Definitions.TryHoldScheduleChangesAsync(version.PackageId))
        {
            disabling = harness.Service.SetPublicationStatusAsync(
                "pub-moved", WorkflowPublicationStatus.Disabled, CancellationToken.None);
            await harness.Packages.DeletePublicationAsync("pub-moved");
            await harness.Packages.SavePublicationAsync(original with { PackageId = "another-package" });
        }

        await Assert.ThrowsAsync<WorkflowPublicationChangeInProgressException>(() => disabling);
        Assert.Equal(WorkflowPublicationStatus.Active, (await harness.Packages.GetPublicationAsync("pub-moved"))!.Status);
    }

    [UnitTest]
    public Task PublishVersion_FailsAfterItsHoldEndedAndTheScheduleWasArmed_KeepsPublicationAndSchedule()
        => FailAPublishAfterItsScheduleWasArmedAsync(undoRead: null);

    [UnitTest]
    public Task PublishVersion_FailsAndItsScheduleCannotBeReadAgain_KeepsPublicationAndSchedule()
        => FailAPublishAfterItsScheduleWasArmedAsync(new InvalidOperationException("definition store unavailable"));

    private static async Task FailAPublishAfterItsScheduleWasArmedAsync(Exception? undoRead)
    {
        var packages = new InMemoryWorkflowPackageStore();
        var inner = new FakeWorkflowDefinitionStore();
        var definitions = new HookedDefinitionStore(inner, async (call, _, _) =>
        {
            if (call == 2)
            {
                inner.Leases = new();
                await CreateService(packages, inner)
                    .SetPublicationStatusAsync("pub-late", WorkflowPublicationStatus.Active, CancellationToken.None);
                inner.NextReadFailure = undoRead;
                throw new InvalidOperationException("definition store unavailable");
            }
        });
        var version = await PublishableVersionAsync(CreateService(packages, definitions), packages);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService(packages, definitions).PublishVersionAsync(
            version.PackageId, version.Version,
            ScheduleRequest("pub-late", enabled: true, scheduleEnabled: true, cron: "0 * * * *"),
            Author(), CancellationToken.None));

        Assert.Equal(WorkflowPublicationStatus.Active, (await packages.GetPublicationAsync("pub-late"))!.Status);
        Assert.Single(await inner.ListScheduledAsync());
    }

    private sealed class Pause
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public Task ReachAsync()
        {
            _reached.SetResult();
            return _resumed.Task;
        }

        public void Resume() => _resumed.SetResult();
    }

    private static async Task<(WorkflowPackageService Service, FakeWorkflowRunStore Runs)> RunnableSchedulesAsync(
        params string[] publicationIds)
    {
        var packages = new InMemoryWorkflowPackageStore();
        var definitions = new FakeWorkflowDefinitionStore();
        var runs = new FakeWorkflowRunStore();
        var engine = new WorkflowOrchestrationEngine(
            runs, definitions, new FakeWorkflowJobExecutor(), new FakeProgressStore(), TimeProvider.System,
            NullLogger<WorkflowOrchestrationEngine>.Instance);
        var service = new WorkflowPackageService(
            packages, new EchoNodeRegistry(), new AllowingJobService(), TimeProvider.System,
            NullLogger<WorkflowPackageService>.Instance, definitions, orchestrationEngine: engine);
        foreach (var publicationId in publicationIds)
        {
            var version = await PublishableVersionAsync(service, packages);
            await service.PublishVersionAsync(
                version.PackageId, version.Version,
                ScheduleRequest(publicationId, enabled: true, scheduleEnabled: true, cron: "0 * * * *"),
                Author(), CancellationToken.None);
        }

        return (service, runs);
    }

    private sealed record RunRequest(string PublicationId, ClaimsPrincipal Caller, string? IdempotencyKey)
    {
        public Dictionary<string, string> Parameters { get; } = new(StringComparer.Ordinal);
    }

    private static Task<WorkflowPublicationRunResult> RunAsync(WorkflowPackageService service, RunRequest request)
        => service.RunPublicationAsync(
            request.PublicationId,
            new RunWorkflowPublicationRequest { IdempotencyKey = request.IdempotencyKey, Parameters = request.Parameters },
            request.Caller,
            CancellationToken.None);

    private static ClaimsPrincipal Caller(string subject)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject), new Claim(ClaimTypes.Name, subject)], "test"));
}
