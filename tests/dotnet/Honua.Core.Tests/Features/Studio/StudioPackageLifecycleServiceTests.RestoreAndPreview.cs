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

        var reloaded = (await service.GetDraftAsync(created.DraftId))!;
        Assert.Equal(created.Generation, reloaded.Generation);
        Assert.Equal("author-a", reloaded.UpdatedBy);
        Assert.Equal(created.UpdatedAt, reloaded.UpdatedAt);
        Assert.Equal(created.Validation.GeneratedAt, reloaded.Validation.GeneratedAt);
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

    [UnitTest]
    public async Task RestoreDraftRevisionAsync_RestoresEnvelopeAsNewGenerationAndPreservesIdentityAndPointers()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero));
        var service = BuildServiceProvider(new InMemoryStudioPackageStore(), timeProvider: clock)
            .GetRequiredService<IStudioPackageLifecycleService>();
        var (created, savedVersion, afterSave, edited) = await SeedVersionedAndEditedDraftAsync(service, clock);

        clock.Advance(TimeSpan.FromMinutes(3));
        var restored = (await service.RestoreDraftRevisionAsync(new RestoreStudioDraftRevisionCommand
        {
            DraftId = created.DraftId,
            TargetGeneration = afterSave.Generation,
            ExpectedGeneration = edited.Generation,
            ActorId = "undo-actor",
        }))!;

        Assert.Equal(edited.Generation + 1, restored.Generation);
        Assert.Equal(created.ItemId, restored.ItemId);
        Assert.Equal("owner-a", restored.OwnerId);
        Assert.Equal("ws-alpha", restored.WorkspaceId);
        Assert.Equal(created.BaseVersionId, restored.BaseVersionId);
        Assert.Equal("author-a", restored.CreatedBy);
        Assert.Equal("undo-actor", restored.UpdatedBy);
        Assert.Equal(clock.GetUtcNow(), restored.UpdatedAt);
        Assert.Equal("POPULATION > 500", restored.Envelope.Body!.Value.GetProperty("where").GetString());
        Assert.Equal(savedVersion.VersionId, (await service.GetPointersAsync(created.ItemId))!.CurrentVersionId);

        var revisions = await service.ListDraftRevisionsAsync(new StudioDraftRevisionQuery(created.DraftId));
        Assert.Contains(revisions, revision => revision.Generation == afterSave.Generation);
        Assert.Contains(revisions, revision => revision.Generation == edited.Generation);
    }

    [UnitTest]
    public async Task RestoreDraftRevisionAsync_RejectsStaleGenerationAndMissingOrForeignRevisionWithoutWrites()
    {
        var service = BuildServiceProvider(new InMemoryStudioPackageStore())
            .GetRequiredService<IStudioPackageLifecycleService>();
        var (draftA, unmodified) = await SeedDraftsForRestoreGuardTestsAsync(service);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreDraftRevisionAsync(
            new RestoreStudioDraftRevisionCommand { DraftId = draftA.DraftId, TargetGeneration = 1, ExpectedGeneration = 1, ActorId = "author-a" }));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RestoreDraftRevisionAsync(
            new RestoreStudioDraftRevisionCommand { DraftId = draftA.DraftId, TargetGeneration = 99, ExpectedGeneration = 2, ActorId = "author-a" }));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RestoreDraftRevisionAsync(
            new RestoreStudioDraftRevisionCommand { DraftId = unmodified.DraftId, TargetGeneration = 1, ExpectedGeneration = 1, ActorId = "author-a" }));
        Assert.Null(await service.RestoreDraftRevisionAsync(
            new RestoreStudioDraftRevisionCommand { DraftId = Guid.NewGuid(), TargetGeneration = 1, ExpectedGeneration = 1, ActorId = "author-a" }));

        Assert.Equal(2, (await service.GetDraftAsync(draftA.DraftId))!.Generation);
        Assert.Single(await service.ListDraftRevisionsAsync(new StudioDraftRevisionQuery(draftA.DraftId)));
        Assert.Empty(await service.ListDraftRevisionsAsync(new StudioDraftRevisionQuery(unmodified.DraftId)));
    }

    private static async Task<(StudioPackageDraft Created, StudioContentVersion Saved, StudioPackageDraft AfterSave, StudioPackageDraft Edited)>
        SeedVersionedAndEditedDraftAsync(IStudioPackageLifecycleService service, MutableTimeProvider clock)
    {
        var created = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "undo-draft",
            WorkspaceId = "ws-alpha",
            OwnerId = "owner-a",
            ActorId = "author-a",
            BaseVersionId = Guid.NewGuid(),
            Envelope = BuildEnvelope("POPULATION > 500", "content.parcels"),
        });
        var saved = (await service.SaveDraftAsVersionAsync(created.DraftId, "v1", "author-a"))!;
        var afterSave = (await service.GetDraftAsync(created.DraftId))!;
        clock.Advance(TimeSpan.FromMinutes(2));
        var edited = (await service.UpdateDraftAsync(created.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = "undo-draft",
            WorkspaceId = "ws-alpha",
            OwnerId = "owner-a",
            ActorId = "author-b",
            Generation = afterSave.Generation,
            Envelope = BuildEnvelope("1=0", "content.parcels"),
        }))!;
        return (created, saved, afterSave, edited);
    }

    private static async Task<(StudioPackageDraft DraftA, StudioPackageDraft Unmodified)>
        SeedDraftsForRestoreGuardTestsAsync(IStudioPackageLifecycleService service)
    {
        var draftA = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "draft-a",
            ActorId = "author-a",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
        });
        var draftB = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "draft-b",
            ActorId = "author-b",
            Envelope = BuildEnvelope("2=2", "content.parcels"),
        });
        await service.UpdateDraftAsync(draftB.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = "draft-b",
            ActorId = "author-b",
            Generation = draftB.Generation,
            Envelope = BuildEnvelope("3=3", "content.parcels"),
        });
        await service.UpdateDraftAsync(draftA.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = "draft-a",
            ActorId = "author-a",
            Generation = draftA.Generation,
            Envelope = BuildEnvelope("4=4", "content.parcels"),
        });
        var unmodified = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "draft-a-no-history",
            ActorId = "author-a",
            Envelope = BuildEnvelope("5=5", "content.parcels"),
        });
        return (draftA, unmodified);
    }
}
