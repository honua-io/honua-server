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
    public async Task SetPublicationStatus_ScheduleArmedWhileActivationIsRefused_LeavesTheScheduleOff()
    {
        var packages = new InMemoryWorkflowPackageStore();
        var definitions = new FakeWorkflowDefinitionStore();
        var service = CreateService(packages, definitions);
        var version = await PublishableVersionAsync(service, packages);
        var published = await service.PublishVersionAsync(
            version.PackageId, version.Version,
            ScheduleRequest("pub-late", enabled: true, scheduleEnabled: true, cron: "0 * * * *"),
            Author(), CancellationToken.None);
        var armed = await definitions.GetAsync(published.WorkflowDefinitionId!);
        await definitions.DeleteAsync(armed!.WorkflowId);
        definitions.AfterMissedRead = () => definitions.SetAsync(armed);

        await Assert.ThrowsAsync<WorkflowPublicationScheduleMissingException>(
            () => service.SetPublicationStatusAsync("pub-late", WorkflowPublicationStatus.Active, CancellationToken.None));

        Assert.Equal(WorkflowPublicationStatus.Disabled, (await packages.GetPublicationAsync("pub-late"))!.Status);
        Assert.Empty(await definitions.ListScheduledAsync());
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
