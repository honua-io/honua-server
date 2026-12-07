// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.WorkflowPackages.Domain;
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
}
