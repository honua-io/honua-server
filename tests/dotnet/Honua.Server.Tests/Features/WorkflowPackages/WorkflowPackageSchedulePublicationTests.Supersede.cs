// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.WorkflowPackages;
using Honua.Server.Tests.Features.Orchestration;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.WorkflowPackages;

public sealed partial class WorkflowPackageSchedulePublicationTests
{
    [UnitTest]
    public async Task Republish_WithoutAPublicationId_LeavesOneArmedScheduleForThePackage()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);

        var first = await harness.Service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest(publicationId: string.Empty, enabled: true, scheduleEnabled: true, cron: "0 0 * * *"),
            Author(),
            CancellationToken.None);
        var second = await harness.Service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest(publicationId: string.Empty, enabled: true, scheduleEnabled: true, cron: "0 0 * * *"),
            Author(),
            CancellationToken.None);

        var scheduled = Assert.Single(await harness.Definitions.ListScheduledAsync());
        Assert.Equal(second.WorkflowDefinitionId, scheduled.WorkflowId);
        var publications = await harness.Service.ListPublicationsAsync(version.PackageId, CancellationToken.None);
        Assert.Equal(WorkflowPublicationStatus.Disabled, publications.Single(item => item.PublicationId == first.PublicationId).Status);
        Assert.Equal(WorkflowPublicationStatus.Active, publications.Single(item => item.PublicationId == second.PublicationId).Status);
    }

    [UnitTest]
    public async Task EnableDisabledOrEarlierSchedulePublication_SupersedesOtherActiveSchedules()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);

        var first = await harness.Service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest("pub-first", enabled: true, scheduleEnabled: true, cron: "0 0 * * *"),
            Author(),
            CancellationToken.None);
        var second = await harness.Service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest("pub-second", enabled: false, scheduleEnabled: true, cron: "30 0 * * *"),
            Author(),
            CancellationToken.None);

        var whileDisabled = Assert.Single(await harness.Definitions.ListScheduledAsync());
        Assert.Equal(first.WorkflowDefinitionId, whileDisabled.WorkflowId);

        await harness.Service.SetPublicationStatusAsync(second.PublicationId, WorkflowPublicationStatus.Active, CancellationToken.None);

        var afterEnableSecond = Assert.Single(await harness.Definitions.ListScheduledAsync());
        Assert.Equal(second.WorkflowDefinitionId, afterEnableSecond.WorkflowId);
        var publicationsAfterSecond = await harness.Service.ListPublicationsAsync(version.PackageId, CancellationToken.None);
        Assert.Equal(WorkflowPublicationStatus.Disabled, publicationsAfterSecond.Single(item => item.PublicationId == first.PublicationId).Status);
        Assert.Equal(WorkflowPublicationStatus.Active, publicationsAfterSecond.Single(item => item.PublicationId == second.PublicationId).Status);

        await harness.Service.SetPublicationStatusAsync(first.PublicationId, WorkflowPublicationStatus.Active, CancellationToken.None);

        var afterEnableFirst = Assert.Single(await harness.Definitions.ListScheduledAsync());
        Assert.Equal(first.WorkflowDefinitionId, afterEnableFirst.WorkflowId);
        var publicationsAfterFirst = await harness.Service.ListPublicationsAsync(version.PackageId, CancellationToken.None);
        Assert.Equal(WorkflowPublicationStatus.Active, publicationsAfterFirst.Single(item => item.PublicationId == first.PublicationId).Status);
        Assert.Equal(WorkflowPublicationStatus.Disabled, publicationsAfterFirst.Single(item => item.PublicationId == second.PublicationId).Status);
    }

    [UnitTest]
    public async Task ActivateSchedulePublication_WhenScheduleDisabled_DoesNotArmOrSupersedeActiveSchedules()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);

        var armed = await harness.Service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest("pub-armed", enabled: true, scheduleEnabled: true, cron: "0 0 * * *"),
            Author(),
            CancellationToken.None);
        var dormant = await harness.Service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest("pub-dormant", enabled: false, scheduleEnabled: false, cron: "30 0 * * *"),
            Author(),
            CancellationToken.None);

        var activated = await harness.Service.SetPublicationStatusAsync(
            dormant.PublicationId,
            WorkflowPublicationStatus.Active,
            CancellationToken.None);

        Assert.NotNull(activated);
        Assert.Equal(WorkflowPublicationStatus.Active, activated!.Status);
        Assert.False(activated.Schedule!.Enabled);
        Assert.False((await harness.Definitions.GetAsync(dormant.WorkflowDefinitionId!))!.Trigger!.Enabled);
        var scheduled = Assert.Single(await harness.Definitions.ListScheduledAsync());
        Assert.Equal(armed.WorkflowDefinitionId, scheduled.WorkflowId);
        var publications = await harness.Service.ListPublicationsAsync(version.PackageId, CancellationToken.None);
        Assert.Equal(WorkflowPublicationStatus.Active, publications.Single(item => item.PublicationId == armed.PublicationId).Status);
    }

    [UnitTest]
    public async Task ConcurrentPublish_WhenLaterPublishWinsHoldFirst_StampsCreatedAtUnderHoldAndSupersedesOtherActiveSchedules()
    {
        var clock = new SteppingTimeProvider(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));
        var packages = new InMemoryWorkflowPackageStore();
        var innerDefinitions = new FakeWorkflowDefinitionStore();
        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var definitions = new DelayedFirstHoldDefinitionStore(innerDefinitions, firstArrived, allowFirst);
        var service = CreateService(packages, definitions, clock);
        var version = await PublishableVersionAsync(service, packages);

        var firstTask = service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest("pub-first", enabled: true, scheduleEnabled: true, cron: "0 0 * * *"),
            Author(),
            CancellationToken.None);
        await firstArrived.Task;

        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await service.PublishVersionAsync(
            version.PackageId,
            version.Version,
            ScheduleRequest("pub-second", enabled: true, scheduleEnabled: true, cron: "30 0 * * *"),
            Author(),
            CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(1));
        allowFirst.SetResult();
        var first = await firstTask;

        Assert.True(first.CreatedAt > second.CreatedAt);
        var scheduled = Assert.Single(await innerDefinitions.ListScheduledAsync());
        Assert.Equal(first.WorkflowDefinitionId, scheduled.WorkflowId);
        var publications = await service.ListPublicationsAsync(version.PackageId, CancellationToken.None);
        Assert.Equal(WorkflowPublicationStatus.Active, publications.Single(item => item.PublicationId == first.PublicationId).Status);
        Assert.Equal(WorkflowPublicationStatus.Disabled, publications.Single(item => item.PublicationId == second.PublicationId).Status);
    }

    private sealed class SteppingTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class DelayedFirstHoldDefinitionStore(
        FakeWorkflowDefinitionStore inner,
        TaskCompletionSource firstArrived,
        TaskCompletionSource allowFirst) : IWorkflowDefinitionStore
    {
        private int _holdCalls;

        public async Task<ResourceHold?> TryHoldScheduleChangesAsync(string packageId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _holdCalls) == 1)
            {
                firstArrived.TrySetResult();
                await allowFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await inner.TryHoldScheduleChangesAsync(packageId, cancellationToken).ConfigureAwait(false);
        }

        public Task<WorkflowDefinition?> GetAsync(string workflowId, CancellationToken cancellationToken = default)
            => inner.GetAsync(workflowId, cancellationToken);

        public Task<bool> TryCreateAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
            => inner.TryCreateAsync(definition, cancellationToken);

        public Task SetAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
            => inner.SetAsync(definition, cancellationToken);

        public Task<bool> TryReplaceAsync(WorkflowDefinition expected, WorkflowDefinition? replacement, CancellationToken cancellationToken = default)
            => inner.TryReplaceAsync(expected, replacement, cancellationToken);

        public Task<IReadOnlyList<WorkflowDefinition>> ListAsync(CancellationToken cancellationToken = default)
            => inner.ListAsync(cancellationToken);

        public Task<IReadOnlyList<WorkflowDefinition>> ListScheduledAsync(CancellationToken cancellationToken = default)
            => inner.ListScheduledAsync(cancellationToken);

        public Task<bool> DeleteAsync(string workflowId, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(workflowId, cancellationToken);

        public Task<bool> TryClaimScheduleFireAsync(string workflowId, DateTimeOffset fireTime, TimeSpan retention, CancellationToken cancellationToken = default)
            => inner.TryClaimScheduleFireAsync(workflowId, fireTime, retention, cancellationToken);

        public Task ReleaseScheduleClaimAsync(string workflowId, DateTimeOffset fireTime, CancellationToken cancellationToken = default)
            => inner.ReleaseScheduleClaimAsync(workflowId, fireTime, cancellationToken);

        public Task<DateTimeOffset?> GetScheduleCursorAsync(string workflowId, CancellationToken cancellationToken = default)
            => inner.GetScheduleCursorAsync(workflowId, cancellationToken);

        public Task AdvanceScheduleCursorAsync(string workflowId, DateTimeOffset fireTime, CancellationToken cancellationToken = default)
            => inner.AdvanceScheduleCursorAsync(workflowId, fireTime, cancellationToken);

        public Task SetPendingScheduleCursorAsync(string workflowId, DateTimeOffset fireTime, CancellationToken cancellationToken = default)
            => inner.SetPendingScheduleCursorAsync(workflowId, fireTime, cancellationToken);

        public Task<IReadOnlyList<WorkflowDefinition>> ListEventTriggeredAsync(CancellationToken cancellationToken = default)
            => inner.ListEventTriggeredAsync(cancellationToken);

        public Task<string?> GetTriggerCursorAsync(string workflowId, string cursorKind, CancellationToken cancellationToken = default)
            => inner.GetTriggerCursorAsync(workflowId, cursorKind, cancellationToken);

        public Task SetTriggerCursorAsync(string workflowId, string cursorKind, string marker, CancellationToken cancellationToken = default)
            => inner.SetTriggerCursorAsync(workflowId, cursorKind, marker, cancellationToken);

        public Task<bool> TryClaimTriggerFireAsync(string workflowId, string cursorKind, string marker, TimeSpan retention, CancellationToken cancellationToken = default)
            => inner.TryClaimTriggerFireAsync(workflowId, cursorKind, marker, retention, cancellationToken);

        public Task ReleaseTriggerClaimAsync(string workflowId, string cursorKind, string marker, CancellationToken cancellationToken = default)
            => inner.ReleaseTriggerClaimAsync(workflowId, cursorKind, marker, cancellationToken);
    }
}
