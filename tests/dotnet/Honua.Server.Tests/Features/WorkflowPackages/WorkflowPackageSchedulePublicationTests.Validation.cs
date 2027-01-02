// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.WorkflowPackages;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.WorkflowPackages;

public sealed partial class WorkflowPackageSchedulePublicationTests
{
    [UnitTest]
    public async Task Publish_InvalidCronExpression_RejectsAndKeepsPriorActiveSchedule()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);
        var active = await harness.Service.PublishVersionAsync(
            version.PackageId, version.Version, ScheduleRequest("pub-working", true, true, "0 6 * * *"), Author(), CancellationToken.None);

        foreach (var badCron in new[] { "0 25 * * *", "every day", "", "   " })
        {
            var badId = $"pub-bad-{Guid.NewGuid():N}"[..16];
            var ex = await Assert.ThrowsAsync<WorkflowPackageValidationException>(() => harness.Service.PublishVersionAsync(
                version.PackageId, version.Version, ScheduleRequest(badId, true, true, badCron), Author(), CancellationToken.None));
            Assert.Contains(ex.Result.Failures, f => f.Code == "INVALID_SCHEDULE_CRON" && f.FieldPath == "schedule.cronExpression");
            Assert.Null(await harness.Packages.GetPublicationAsync(badId));
        }

        Assert.Equal(WorkflowPublicationStatus.Active, (await harness.Packages.GetPublicationAsync(active.PublicationId))!.Status);
        Assert.Equal(active.WorkflowDefinitionId, Assert.Single(await harness.Definitions.ListScheduledAsync()).WorkflowId);
    }

    [UnitTest]
    public async Task Publish_UnknownTimeZone_RejectsAndKeepsPriorActiveSchedule()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);
        var active = await harness.Service.PublishVersionAsync(
            version.PackageId, version.Version, ScheduleRequest("pub-working", true, true, "0 6 * * *"), Author(), CancellationToken.None);
        var badRequest = new PublishWorkflowPackageRequest
        {
            PublicationId = "pub-bad-tz",
            Target = WorkflowPublicationTarget.Schedule,
            Enabled = true,
            Schedule = new WorkflowSchedule { CronExpression = "0 6 * * *", TimeZone = "Mars/Base", Enabled = true }
        };

        var ex = await Assert.ThrowsAsync<WorkflowPackageValidationException>(() => harness.Service.PublishVersionAsync(
            version.PackageId, version.Version, badRequest, Author(), CancellationToken.None));

        Assert.Contains(ex.Result.Failures, f => f.Code == "INVALID_SCHEDULE_TIMEZONE" && f.FieldPath == "schedule.timeZone");
        Assert.Null(await harness.Packages.GetPublicationAsync("pub-bad-tz"));
        Assert.Equal(WorkflowPublicationStatus.Active, (await harness.Packages.GetPublicationAsync(active.PublicationId))!.Status);
        Assert.Equal(active.WorkflowDefinitionId, Assert.Single(await harness.Definitions.ListScheduledAsync()).WorkflowId);
    }

    [UnitTest]
    public async Task Publish_BlankTimeZone_NormalizesToNullAndKeepsScheduleRunnable()
    {
        var harness = CreateHarness();
        var version = await PublishableVersionAsync(harness);

        foreach (var blankTimeZone in new[] { "", "   " })
        {
            var pubId = $"pub-blank-tz-{Guid.NewGuid():N}"[..16];
            var request = new PublishWorkflowPackageRequest
            {
                PublicationId = pubId,
                Target = WorkflowPublicationTarget.Schedule,
                Enabled = true,
                Schedule = new WorkflowSchedule { CronExpression = "0 6 * * *", TimeZone = blankTimeZone, Enabled = true }
            };

            var publication = await harness.Service.PublishVersionAsync(
                version.PackageId, version.Version, request, Author(), CancellationToken.None);

            Assert.Equal(WorkflowPublicationStatus.Active, publication.Status);
            Assert.Null(publication.Schedule?.TimeZone);
            var definition = await harness.Definitions.GetAsync(publication.WorkflowDefinitionId!);
            Assert.NotNull(definition);
            Assert.Null(definition!.Trigger!.TimeZone);
        }
    }
}
