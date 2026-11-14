// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Server.Features.Orchestration;
using Honua.Server.Features.WorkflowPackages;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Orchestration;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class WorkflowRunAdmissionTests
{
    private const string FireTime = "2026-11-14T12:00:00.0000000+00:00";
    private static readonly ClaimsPrincipal Requester = new(
        new ClaimsIdentity([new Claim(ClaimTypes.Name, "author")], "TestAuth"));

    [IntegrationTheory]
    [InlineData(FireTime)]
    [InlineData("2026-11-14T07:00:00.0000000-05:00")]
    public async Task CreateRunAsync_CronReplayOnAnotherHost_ReturnsExistingRunWithoutResettingState(string replayTime)
    {
        var definition = Definition();
        WorkflowRun running;
        await using (var first = CreateHost())
        {
            await first.InitializeAsync();
            var store = first.GetService<IWorkflowRunStore>();
            var created = await Engine(store).CreateRunAsync(
                definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
            running = created with { Status = WorkflowRunStatus.Running, ErrorMessage = "preserve durable state" };
            await store.SetAsync(running);
        }

        await using var second = CreateHost();
        await second.InitializeAsync();
        var otherStore = second.GetService<IWorkflowRunStore>();
        var replayed = await Engine(otherStore).CreateRunAsync(
            definition, WorkflowTriggerKind.Cron, Requester, Occurrence(replayTime));

        replayed.Should().BeEquivalentTo(running);
        (await otherStore.ListByWorkflowAsync(definition.WorkflowId)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task CreateRunAsync_CronReplay_PreservesProgressAndCountsOnlyOneCreation()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var definition = Definition();
        var progress = new FakeProgressStore();
        var engine = Engine(host.GetService<IWorkflowRunStore>(), progress: progress);
        var creationCounter = OrchestrationTelemetry.RunsCreated;
        long creations = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (ReferenceEquals(instrument, creationCounter))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == OrchestrationTelemetry.Tags.WorkflowId
                    && Equals(tag.Value, definition.WorkflowId))
                {
                    Interlocked.Add(ref creations, value);
                }
            }
        });
        listener.Start();
        var created = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var runningProgress = WorkflowProgress.CreateForPendingRun(
            created.RunId, definition.WorkflowId, 1, created.CreatedAt) with
        {
            RunStatus = WorkflowRunStatus.Running,
            CurrentPhase = "Extracting"
        };
        await progress.SetProgressAsync(created.RunId, runningProgress);

        var replayed = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        replayed.RunId.Should().Be(created.RunId);
        progress.Snapshot.Should().ContainSingle();
        progress.Snapshot[created.RunId].Should().BeSameAs(runningProgress);
        Interlocked.Read(ref creations).Should().Be(1);
    }

    [IntegrationTest]
    public async Task CreateRunAsync_ConcurrentCronAdmissionAcrossHosts_ReturnsOnePersistedRun()
    {
        await using var first = CreateHost();
        await first.InitializeAsync();
        await using var second = CreateHost();
        await second.InitializeAsync();
        var definition = Definition();
        var firstStore = first.GetService<IWorkflowRunStore>();
        var secondStore = second.GetService<IWorkflowRunStore>();

        var runs = await Task.WhenAll(
            Engine(firstStore).CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime)),
            Engine(secondStore).CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime)));

        runs[0].RunId.Should().Be(runs[1].RunId);
        (await secondStore.ListByWorkflowAsync(definition.WorkflowId)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task CreateRunAsync_CronReplayWithoutAuthorSnapshot_RefusesAdmission()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition();
        var created = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        var replay = () => engine.CreateRunAsync(definition with { AuthorSecurityContext = null },
            WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        await replay.Should().ThrowAsync<WorkflowDefinitionValidationException>();
        (await store.GetAsync(created.RunId)).Should().BeEquivalentTo(created);
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task CreateRunAsync_CronReplayAfterExecutionPermissionRevoked_RefusesAdmission()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var executor = new FakeWorkflowJobExecutor();
        var engine = Engine(store, executor);
        var definition = Definition();
        var created = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        executor.DenyExecutionAuthorizationForPlanIds.Add(definition.Steps[0].Plan.PlanId);

        var replay = () => engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        await replay.Should().ThrowAsync<UnauthorizedAccessException>();
        (await store.GetAsync(created.RunId)).Should().BeEquivalentTo(created);
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task CreateRunAsync_DistinctCronOccurrenceOrPackageRevision_CreatesSeparateRuns()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition();

        var first = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var next = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester,
            Occurrence("2026-11-14T12:01:00.0000000+00:00"));
        var revision = definition with
        {
            Metadata = new Dictionary<string, string> { [WorkflowPackageMetadataKeys.PackageHash] = "revision-b" }
        };
        var changed = await engine.CreateRunAsync(revision, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        new[] { first.RunId, next.RunId, changed.RunId }.Should().OnlyHaveUniqueItems();
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().HaveCount(3);
    }

    [IntegrationTest]
    public async Task CreateRunAsync_RecompiledPackageWithNewTimestamps_ReusesOccurrence()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition();
        var created = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var recompiled = definition with
        {
            CreatedAt = definition.CreatedAt.AddMinutes(1),
            UpdatedAt = definition.UpdatedAt.AddMinutes(1)
        };

        var replayed = await engine.CreateRunAsync(recompiled, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        replayed.Should().BeEquivalentTo(created);
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().ContainSingle();
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateRunAsync_ChangedCompiledPlan_CreatesNewOccurrence(bool hasPackageHash)
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition();
        if (!hasPackageHash)
        {
            definition = definition with { Metadata = new Dictionary<string, string>() };
        }
        var created = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var replayed = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var step = definition.Steps[0];
        var changed = definition with
        {
            Steps = [step with
            {
                Plan = step.Plan with
                {
                    Steps = [step.Plan.Steps[0] with { ProcessId = "changed-process" }]
                }
            }]
        };

        var changedRun = await engine.CreateRunAsync(changed, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        replayed.RunId.Should().Be(created.RunId);
        changedRun.RunId.Should().NotBe(created.RunId);
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().HaveCount(2);
    }

    [IntegrationTest]
    public async Task CreateRunAsync_UnchangedPackageGraphWithChangedScheduleOrAuthor_CreatesSeparateRuns()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition() with
        {
            Trigger = new WorkflowTrigger { Kind = WorkflowTriggerKind.Cron, CronExpression = "* * * * *", TimeZone = "UTC" }
        };
        var scheduled = definition with
        {
            Trigger = definition.Trigger! with { CronExpression = "*/5 * * * *" }
        };
        var rebound = definition with
        {
            AuthorSecurityContext = definition.AuthorSecurityContext! with { TenantId = "other-tenant" }
        };

        var first = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var changedSchedule = await engine.CreateRunAsync(scheduled, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var changedAuthor = await engine.CreateRunAsync(rebound, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        new[] { first.RunId, changedSchedule.RunId, changedAuthor.RunId }.Should().OnlyHaveUniqueItems();
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().HaveCount(3);
    }

    [IntegrationTest]
    public async Task CreateRunAsync_ReorderedMetadataAndAuthorClaims_ReusesOccurrence()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition() with
        {
            Metadata = new Dictionary<string, string>
            {
                [WorkflowPackageMetadataKeys.PackageHash] = "revision-a",
                [WorkflowPackageMetadataKeys.PackageId] = "package-a"
            },
            AuthorSecurityContext = new JobSecurityContext("author", null,
                [new JobSecurityClaim("region", "north"), new JobSecurityClaim("department", "planning")])
        };
        var reordered = definition with
        {
            Metadata = new Dictionary<string, string>
            {
                [WorkflowPackageMetadataKeys.PackageId] = "package-a",
                [WorkflowPackageMetadataKeys.PackageHash] = "revision-a"
            },
            AuthorSecurityContext = definition.AuthorSecurityContext! with
            {
                Claims = definition.AuthorSecurityContext!.Claims.Reverse().ToArray()
            }
        };

        var first = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));
        var replayed = await engine.CreateRunAsync(reordered, WorkflowTriggerKind.Cron, Requester, Occurrence(FireTime));

        replayed.RunId.Should().Be(first.RunId);
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task CreateRunAsync_ManualRequestsWithSameMetadata_CreateSeparateRuns()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition();

        var first = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Requester, Occurrence(FireTime));
        var second = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Requester, Occurrence(FireTime));

        second.RunId.Should().NotBe(first.RunId);
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().HaveCount(2);
    }

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("not-a-timestamp")]
    public async Task CreateRunAsync_CronWithMalformedOccurrence_RejectsBeforePersistence(string fireTime)
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var definition = Definition();

        var create = () => Engine(store).CreateRunAsync(
            definition, WorkflowTriggerKind.Cron, Requester, Occurrence(fireTime));

        await create.Should().ThrowAsync<WorkflowDefinitionValidationException>();
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task CreateRunAsync_CronWithoutOccurrenceMetadata_PreservesFreshRunCompatibility()
    {
        await using var host = CreateHost();
        await host.InitializeAsync();
        var store = host.GetService<IWorkflowRunStore>();
        var engine = Engine(store);
        var definition = Definition();

        var first = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester);
        var second = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Cron, Requester);

        second.RunId.Should().NotBe(first.RunId);
        (await store.ListByWorkflowAsync(definition.WorkflowId)).Should().HaveCount(2);
    }

    private static Dictionary<string, string> Occurrence(string fireTime) => new() { ["scheduler.fire_time"] = fireTime };

    private static WorkflowOrchestrationEngine Engine(
        IWorkflowRunStore store, FakeWorkflowJobExecutor? executor = null, FakeProgressStore? progress = null) => new(
        store, new FakeWorkflowDefinitionStore(), executor ?? new FakeWorkflowJobExecutor(), progress ?? new FakeProgressStore(),
        TimeProvider.System, NullLogger<WorkflowOrchestrationEngine>.Instance);

    private static WorkflowDefinition Definition() => new()
    {
        WorkflowId = Guid.NewGuid().ToString("N"),
        Name = "cron admission",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        AuthorSecurityContext = new JobSecurityContext("author", TenantId: null, []),
        Metadata = new Dictionary<string, string> { [WorkflowPackageMetadataKeys.PackageHash] = "revision-a" },
        Steps = [new WorkflowStepDefinition
        {
            StepId = "extract",
            Plan = new AnalysisPlan
            {
                PlanId = "admission-plan",
                IntentId = "admission-intent",
                Steps = [new AnalysisPlanStep { StepId = "extract", Kind = AnalysisPlanStepKind.Geoprocess, ProcessId = "noop" }]
            }
        }]
    };

    private static WebAppFixture CreateHost() => new WebAppFixture()
        .WithProductionJobSubstrate()
        .ConfigureWebHost(builder => builder.UseSetting("ConnectionStrings:redis", string.Empty));
}
