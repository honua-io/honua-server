// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Geoprocessing;
using Honua.Server.Features.Orchestration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Orchestration;

public sealed partial class WorkflowSchedulerBackgroundServiceTests
{
    [UnitTest]
    public async Task TickAsync_RefusedFiring_RecordsAFailedRunAndRaisesAnOpsNotice()
    {
        var start = new DateTimeOffset(2026, 4, 16, 12, 0, 0, TimeSpan.Zero);
        var harness = BuildHarness(start);
        var definition = BuildCronDefinition(start, "0 * * * *") with { AuthorSecurityContext = null };
        await harness.Definitions.TryCreateAsync(definition);
        var notices = new RecordingOpsNoticeSink();
        using var scheduler = SchedulerWithNotices(harness, notices);

        harness.Clock.Advance(TimeSpan.FromMinutes(65));
        await scheduler.TickAsync(CancellationToken.None);

        var run = Assert.Single(harness.RunStore.Snapshot);
        Assert.Equal(WorkflowRunStatus.Failed, run.Status);
        Assert.Equal(WorkflowTriggerKind.Cron, run.TriggerKind);
        Assert.Equal(WorkflowSchedulerBackgroundService.RefusedRunId(definition.WorkflowId, start.AddMinutes(60)), run.RunId);
        Assert.Contains("Republish", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(
            start.AddMinutes(60).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            run.Metadata["scheduler.fire_time"]);
        var notice = Assert.Single(notices.Raised);
        Assert.Equal(definition.WorkflowId, notice.Attributes!["workflowId"]);
        Assert.Contains(definition.Name, notice.Title, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task TickAsync_PlanTheInstallationCannotRun_RecordsTheReasonOnTheFailedRun()
    {
        var start = new DateTimeOffset(2026, 4, 16, 12, 0, 0, TimeSpan.Zero);
        var harness = BuildHarness(start);
        await harness.Definitions.TryCreateAsync(BuildCronDefinition(start, "0 * * * *"));
        harness.JobService.PlanRefusal = new GeoprocessingValidationException("Operation 'gdal.gdalwarp' needs a native GDAL worker");
        using var scheduler = SchedulerWithNotices(harness, new RecordingOpsNoticeSink());

        harness.Clock.Advance(TimeSpan.FromMinutes(65));
        await scheduler.TickAsync(CancellationToken.None);

        var run = Assert.Single(harness.RunStore.Snapshot);
        Assert.Equal(WorkflowRunStatus.Failed, run.Status);
        Assert.Contains("gdal.gdalwarp", run.ErrorMessage, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task TickAsync_FiringThatKeepsFailing_IsRetriedThenRecordedAsFailed()
    {
        var start = new DateTimeOffset(2026, 4, 16, 12, 0, 0, TimeSpan.Zero);
        var harness = BuildHarness(start);
        var definition = BuildCronDefinition(start, "0 * * * *");
        await harness.Definitions.TryCreateAsync(definition);
        harness.JobService.DenyExecutionAuthorizationForPlanIds.Add("plan-a");
        var notices = new RecordingOpsNoticeSink();
        using var scheduler = SchedulerWithNotices(harness, notices);
        harness.Clock.Advance(TimeSpan.FromMinutes(65));

        for (var tick = 1; tick < WorkflowSchedulerBackgroundService.MaxFiringAttempts; tick++)
        {
            await scheduler.TickAsync(CancellationToken.None);
        }

        Assert.Empty(harness.RunStore.Snapshot);
        Assert.Null(await harness.Definitions.GetScheduleCursorAsync(definition.WorkflowId));

        await scheduler.TickAsync(CancellationToken.None);

        var run = Assert.Single(harness.RunStore.Snapshot);
        Assert.Equal(WorkflowRunStatus.Failed, run.Status);
        Assert.Single(notices.Raised);
        Assert.True(await harness.Definitions.GetScheduleCursorAsync(definition.WorkflowId) >= start.AddMinutes(60));

        await scheduler.TickAsync(CancellationToken.None);
        Assert.Single(harness.RunStore.Snapshot);
    }

    [UnitTest]
    public async Task TickAsync_RefusalThatCannotBeStored_KeepsTheOccurrenceForTheNextTick()
    {
        var start = new DateTimeOffset(2026, 4, 16, 12, 0, 0, TimeSpan.Zero);
        var harness = BuildHarness(start);
        var definition = BuildCronDefinition(start, "0 * * * *") with { AuthorSecurityContext = null };
        await harness.Definitions.TryCreateAsync(definition);
        var notices = new RecordingOpsNoticeSink();
        using var scheduler = SchedulerWithNotices(harness, notices);
        harness.Clock.Advance(TimeSpan.FromMinutes(65));
        harness.RunStore.NextTryCreateFailure = new InvalidOperationException("run store unavailable");

        await scheduler.TickAsync(CancellationToken.None);

        Assert.Empty(harness.RunStore.Snapshot);
        Assert.Empty(notices.Raised);
        Assert.Null(await harness.Definitions.GetScheduleCursorAsync(definition.WorkflowId));

        await scheduler.TickAsync(CancellationToken.None);

        Assert.Equal(WorkflowRunStatus.Failed, Assert.Single(harness.RunStore.Snapshot).Status);
        Assert.Single(notices.Raised);
        Assert.True(await harness.Definitions.GetScheduleCursorAsync(definition.WorkflowId) >= start.AddMinutes(60));
    }

    private static WorkflowSchedulerBackgroundService SchedulerWithNotices(SchedulerHarness harness, IOpsNoticeSink notices)
        => new(harness.Definitions, harness.Engine, harness.Clock, NullLogger<WorkflowSchedulerBackgroundService>.Instance)
        {
            Notices = notices
        };

    private sealed class RecordingOpsNoticeSink : IOpsNoticeSink
    {
        private readonly List<OpsNotice> _raised = [];

        public IReadOnlyList<OpsNotice> Raised => _raised;

        public Task RaiseAsync(OpsNotice notice, CancellationToken cancellationToken = default)
        {
            _raised.Add(notice);
            return Task.CompletedTask;
        }
    }
}
