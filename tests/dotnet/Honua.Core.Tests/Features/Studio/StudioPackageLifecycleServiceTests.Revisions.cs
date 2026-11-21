// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Tests.Features.Studio;

public sealed partial class StudioPackageLifecycleServiceTests
{
    [UnitTest]
    public async Task PreviewPlanAsync_DoesNotMutateDraftGenerationValidationOrAuditFields()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryStudioPackageStore();
        var service = BuildServiceProvider(store, timeProvider: clock).GetRequiredService<IStudioPackageLifecycleService>();
        var created = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "preview-readonly-query",
            WorkspaceId = "studio",
            OwnerId = "owner-a",
            ActorId = "author-a",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
        });

        clock.Advance(TimeSpan.FromMinutes(5));
        var plan = await service.PreviewPlanAsync(created.DraftId, "reviewer-b");

        Assert.NotNull(plan);
        Assert.Equal(created.DraftId, plan!.DraftId);
        Assert.Equal(StudioPackageFamily.Query, plan.Family);
        Assert.True(plan.Synchronous);
        Assert.False(plan.RequiresJob);
        Assert.Equal(StudioPackageValidationStatus.Valid, plan.Validation.Status);

        var reloaded = await service.GetDraftAsync(created.DraftId);
        Assert.NotNull(reloaded);
        Assert.Equal(created.Generation, reloaded!.Generation);
        Assert.Equal("author-a", reloaded.UpdatedBy);
        Assert.Equal(created.UpdatedAt, reloaded.UpdatedAt);
        Assert.Equal(created.Validation.ValidatedAt, reloaded.Validation.ValidatedAt);
        Assert.Empty(await store.ListDraftRevisionsAsync(new StudioDraftRevisionQuery(created.DraftId)));
    }

    [UnitTest]
    public async Task PreviewPlanAsync_ClassifiesBackgroundFamiliesAndReturnsNullForMissingDraft()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var workflowDraft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "preview-workflow",
            ActorId = "author-a",
            Envelope = new StudioPackageEnvelope
            {
                Family = StudioPackageFamily.Workflow,
                SchemaVersion = "1.0",
                Format = "honua-workflow/v1",
                Body = JsonSerializer.SerializeToElement(new { name = "wf", steps = Array.Empty<object>() }),
            },
        });

        var plan = await service.PreviewPlanAsync(workflowDraft.DraftId, "reviewer-b");

        Assert.NotNull(plan);
        Assert.False(plan!.Synchronous);
        Assert.True(plan.RequiresJob);
        Assert.Contains("plan-background-preview-job", plan.Steps);
        Assert.Null(await service.PreviewPlanAsync(Guid.NewGuid(), "reviewer-b"));
    }
}
