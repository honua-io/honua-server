// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Orchestration.Domain;
using Honua.Server.Features.Orchestration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Orchestration;

public sealed partial class WorkflowSchedulerBackgroundServiceTests
{
    private static readonly DateTimeOffset KillTestStart = new(2026, 4, 16, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public async Task TickAsync_ReplicaKilledBeforeTheRunIsStored_AnotherReplicaFiresTheOccurrenceWithinMinutes()
    {
        var harness = await DueHourlyWorkflowAsync();
        harness.RunStore.NextTryCreateFailure = new ProcessKilledException();
        await Assert.ThrowsAsync<ProcessKilledException>(() => harness.Scheduler.TickAsync(CancellationToken.None));
        using var survivor = AnotherReplica(harness);

        await survivor.TickAsync(CancellationToken.None);
        Assert.Empty(harness.RunStore.Snapshot);

        harness.Clock.Advance(TimeSpan.FromMinutes(6));
        await survivor.TickAsync(CancellationToken.None);

        AssertFiredOnce(harness);
    }

    [UnitTest]
    public async Task TickAsync_ReplicaKilledAfterTheRunIsStored_DoesNotRunTheOccurrenceAgain()
    {
        var harness = await DueHourlyWorkflowAsync();
        harness.Definitions.NextPendingCursorFailure = new ProcessKilledException();
        await Assert.ThrowsAsync<ProcessKilledException>(() => harness.Scheduler.TickAsync(CancellationToken.None));
        using var survivor = AnotherReplica(harness);

        harness.Clock.Advance(TimeSpan.FromMinutes(6));
        await survivor.TickAsync(CancellationToken.None);

        AssertFiredOnce(harness);
        Assert.Equal(KillTestStart.AddHours(1), await harness.Definitions.GetScheduleCursorAsync("wf-cron"));

        harness.Clock.Advance(TimeSpan.FromHours(1));
        await survivor.TickAsync(CancellationToken.None);
        Assert.Equal(2, harness.RunStore.Snapshot.Count);
    }

    private static async Task<SchedulerHarness> DueHourlyWorkflowAsync()
    {
        var harness = BuildHarness(KillTestStart);
        await harness.Definitions.TryCreateAsync(BuildCronDefinition(KillTestStart, "0 * * * *"));
        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        return harness;
    }

    private static WorkflowSchedulerBackgroundService AnotherReplica(SchedulerHarness harness)
        => new(harness.Definitions, harness.Engine, harness.Clock, NullLogger<WorkflowSchedulerBackgroundService>.Instance);

    private static void AssertFiredOnce(SchedulerHarness harness)
    {
        var run = Assert.Single(harness.RunStore.Snapshot);
        Assert.Equal(WorkflowRunStatus.Pending, run.Status);
        Assert.Equal(
            KillTestStart.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            run.Metadata["scheduler.fire_time"]);
    }

    // The scheduler handles every other exception, so only this type leaves its claim behind as a killed process does.
    private sealed class ProcessKilledException : OutOfMemoryException;
}
