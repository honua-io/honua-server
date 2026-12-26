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
    public async Task ListAsync_JobSource_FindsLongRunningJobCreatedBeforeFromBeyondScanLimit()
    {
        var now = DateTimeOffset.UtcNow;
        var jobStore = new FakeExecutionJobStore();
        jobStore.Add(Enumerable.Range(0, 250)
            .Select(index => NewExecutionJob($"idle-{index}", now.AddHours(-2), ExecutionJobStatus.Succeeded, createdAt: now.AddHours(-3)))
            .Append(NewExecutionJob("long-running", now, ExecutionJobStatus.Running, createdAt: now.AddDays(-2)))
            .ToArray());

        var feed = new LocalOperateEventFeed(NullLogger<LocalOperateEventFeed>.Instance, jobStore: jobStore);
        var page = await feed.ListAsync(new OperateEventFilter
        {
            Kinds = [OperateEventKind.Job],
            From = now.AddMinutes(-10),
            PageSize = 10
        });

        page.Items.Should().ContainSingle().Which.OperationId.Should().Be("long-running");
        jobStore.SeenQueries.Should().OnlyContain(query => query.CreatedFrom == null && query.UpdatedFrom == now.AddMinutes(-10));
    }

    [UnitTest]
    public async Task ListAsync_CursorPagination_StreamsAllEventsIncludingSameTimestampTies()
    {
        var timestamp = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var jobStore = new FakeExecutionJobStore();
        jobStore.Add(
            NewExecutionJob("job-a", timestamp, ExecutionJobStatus.Succeeded),
            NewExecutionJob("job-b", timestamp, ExecutionJobStatus.Succeeded),
            NewExecutionJob("job-c", timestamp, ExecutionJobStatus.Succeeded),
            NewExecutionJob("job-d", timestamp.AddMinutes(-5), ExecutionJobStatus.Succeeded));

        var feed = new LocalOperateEventFeed(NullLogger<LocalOperateEventFeed>.Instance, jobStore: jobStore);
        var collected = new List<string>();
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < 5; pageNumber++)
        {
            var page = await feed.ListAsync(new OperateEventFilter
            {
                Kinds = [OperateEventKind.Job],
                PageSize = 2,
                Cursor = cursor
            });
            collected.AddRange(page.Items.Select(item => item.OperationId!));
            cursor = page.NextCursor;
            if (cursor is null)
            {
                break;
            }
        }

        collected.Should().Equal("job-c", "job-b", "job-a", "job-d");
        cursor.Should().BeNull();
    }
}
