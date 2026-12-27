// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Observability;

public sealed partial class LocalOperateEventFeedTests
{
    [UnitTest]
    public async Task ListAsync_JobSource_MatchBeyondTheScanLimit_ReportsThatTheReadStoppedEarly()
    {
        var now = DateTimeOffset.UtcNow;
        var jobStore = new FakeExecutionJobStore();
        jobStore.Add(Enumerable.Range(0, 200)
            .Select(index => NewExecutionJob($"other-job-{index}", now, ExecutionJobStatus.Succeeded, createdAt: now.AddMinutes(-1)))
            .Append(NewExecutionJob("target-job", now, ExecutionJobStatus.Succeeded, createdAt: now.AddDays(-1)))
            .ToArray());

        var feed = new LocalOperateEventFeed(NullLogger<LocalOperateEventFeed>.Instance, jobStore: jobStore);
        var page = await feed.ListAsync(new OperateEventFilter
        {
            Kinds = [OperateEventKind.Job],
            From = now.AddMinutes(-10),
            PageSize = 10
        });

        page.Items.Should().HaveCount(10);
        page.PartialResult.Should().BeFalse();
        page.Truncated.Should().BeTrue();
        page.NextCursor.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    public async Task ListAsync_JobSource_EveryPageRead_IsComplete()
    {
        var now = DateTimeOffset.UtcNow;
        var jobStore = new FakeExecutionJobStore();
        jobStore.Add(Enumerable.Range(0, 200)
            .Select(index => NewExecutionJob($"idle-{index}", now.AddHours(-2), ExecutionJobStatus.Succeeded))
            .ToArray());

        var feed = new LocalOperateEventFeed(NullLogger<LocalOperateEventFeed>.Instance, jobStore: jobStore);
        var page = await feed.ListAsync(new OperateEventFilter
        {
            Kinds = [OperateEventKind.Job],
            From = now.AddMinutes(-10),
            PageSize = 10
        });

        page.PartialResult.Should().BeFalse();
        page.Truncated.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("unreadable")]
    public async Task ListAsync_JobSource_UnreadableProgress_IsReportedAsPartial(string? operationId)
    {
        var progressStore = new FakeProgressStore { UnreadableOperationId = "unreadable" };
        progressStore.Add(NewJob("readable", DateTimeOffset.UtcNow));
        progressStore.Add(NewJob("unreadable", DateTimeOffset.UtcNow));

        var feed = new LocalOperateEventFeed(NullLogger<LocalOperateEventFeed>.Instance, progressStore: progressStore);
        var page = await feed.ListAsync(new OperateEventFilter
        {
            Kinds = [OperateEventKind.Job],
            OperationId = operationId,
            PageSize = 10
        });

        page.PartialResult.Should().BeTrue();
        page.SourceErrors.Should().Contain(OperateEventKind.Job, LocalOperateEventFeed.UnreadableProgress);
    }
}
