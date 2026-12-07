// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Honua.Core.Features.Studio;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.Core.Features.Studio.Services.Bridging;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Tests.Features.Studio;

public sealed partial class StudioPackageLifecycleServiceTests
{
    [UnitTest]
    public async Task CreateDraft_ConcurrentOwners_CannotAttachToAnotherOwnersItem()
    {
        var store = new InMemoryStudioPackageStore();
        var service = BuildServiceProvider(store).GetRequiredService<IStudioPackageLifecycleService>();
        var itemId = Guid.NewGuid();

        var creates = new[] { "owner-a", "owner-b" }.Select(owner =>
            service.CreateDraftAsync(new CreateStudioPackageDraftCommand
            {
                ItemId = itemId,
                PackageKey = $"race-{owner}",
                WorkspaceId = "studio",
                OwnerId = owner,
                ActorId = owner,
                Envelope = BuildEnvelope("1=1", "content.parcels"),
            })).ToArray();

        var results = await Task.WhenAll(
            creates.Select(async operation =>
            {
                try
                {
                    return (Draft: (StudioPackageDraft?)await operation, Error: (Exception?)null);
                }
                catch (StudioCompositionConflictException ex)
                {
                    return (Draft: (StudioPackageDraft?)null, Error: ex);
                }
            }));

        Assert.Single(results, result => result.Draft is not null);
        var rejected = Assert.Single(results, result => result.Error is not null);
        Assert.IsType<StudioCompositionConflictException>(rejected.Error);

        var pointers = await store.GetPointersAsync(itemId);
        Assert.NotNull(pointers);
        Assert.Single((await store.ListDraftsAsync(new StudioPackageDraftQuery { SearchTerm = "race-owner-" })).Items);
    }

    [UnitTest]
    public async Task CreateDraft_AuthorizedMixedOwner_AttachesToStableExistingItem()
    {
        var store = new InMemoryStudioPackageStore();
        var service = BuildServiceProvider(store).GetRequiredService<IStudioPackageLifecycleService>();
        var itemId = Guid.NewGuid();
        await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            ItemId = itemId,
            PackageKey = "mixed-owner-a",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
        });

        var mixed = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            ItemId = itemId,
            PackageKey = "mixed-owner-b",
            OwnerId = "owner-b",
            ActorId = "owner-b",
            ExpectedExistingItemOwnerId = "owner-a",
            ExpectedExistingItemPresent = true,
            Envelope = BuildEnvelope("1=1", "content.parcels"),
        });

        Assert.Equal("owner-b", mixed.OwnerId);
        Assert.Equal("owner-a", (await store.GetPointersAsync(itemId))!.OwnerId);
    }

    [UnitTest]
    public async Task ReopenVersion_MixedOwner_DoesNotRewriteItemMetadata()
    {
        var store = new InMemoryStudioPackageStore();
        var service = BuildServiceProvider(store).GetRequiredService<IStudioPackageLifecycleService>();
        var itemId = Guid.NewGuid();
        await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            ItemId = itemId,
            PackageKey = "item-owner-key",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
        });
        var mixed = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            ItemId = itemId,
            PackageKey = "draft-owner-key",
            OwnerId = "owner-b",
            ActorId = "owner-b",
            ExpectedExistingItemOwnerId = "owner-a",
            ExpectedExistingItemPresent = true,
            Envelope = BuildEnvelope("2=2", "content.parcels"),
        });
        var version = await service.SaveDraftAsVersionAsync(mixed.DraftId, "mixed", "owner-b");
        var before = await store.ListContentItemsAsync(new StudioContentItemQuery());

        await service.ReopenVersionAsync(itemId, version!.VersionId, "owner-b");

        var after = await store.ListContentItemsAsync(new StudioContentItemQuery());
        Assert.Single(after.Items);
        Assert.Equal(before.Items[0].PackageKey, after.Items[0].PackageKey);
        Assert.Equal("owner-a", after.Items[0].OwnerId);
    }

    [UnitTest]
    public async Task SaveDraftAsVersion_WithExpectedGeneration_VersionsOnlyThatGeneration()
    {
        // Callers that apply an edit and then version it (the live-collaboration checkpoint) must
        // be able to bind the version to the generation their edit produced: this method re-reads
        // the draft, so a concurrent update landing in between would otherwise be versioned in
        // place of the caller's edit — silently dropping it.
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "generation-checked-save",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });

        var applied = await service.UpdateDraftAsync(draft.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = draft.PackageKey,
            WorkspaceId = draft.WorkspaceId,
            OwnerId = draft.OwnerId,
            Envelope = BuildEnvelope("POPULATION > 1000", "content.parcels"),
            Generation = draft.Generation,
            ActorId = "tester",
        });
        Assert.NotNull(applied);

        // A competing writer advances the draft past the generation the caller just produced.
        var competing = await service.UpdateDraftAsync(applied!.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = applied.PackageKey,
            WorkspaceId = applied.WorkspaceId,
            OwnerId = applied.OwnerId,
            Envelope = BuildEnvelope("POPULATION > 2000", "content.parcels"),
            Generation = applied.Generation,
            ActorId = "other",
        });
        Assert.NotNull(competing);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SaveDraftAsVersionAsync(
                applied.DraftId, "raced save", "tester", expectedGeneration: applied.Generation));

        // No version was minted, and the current generation still versions normally.
        Assert.Empty(await service.ListVersionsAsync(applied.ItemId));

        var version = await service.SaveDraftAsVersionAsync(
            applied.DraftId, "current save", "tester", expectedGeneration: competing!.Generation);
        Assert.NotNull(version);
        Assert.Equal(1, version!.VersionNumber);
    }

    [UnitTest]
    public async Task SaveDraftAsVersion_FromDraftReopenedOnOlderVersion_RefusesAndKeepsNewerVersionCurrent()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var first = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-app",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "author-a",
        });
        var v1 = (await service.SaveDraftAsVersionAsync(first.DraftId, "v1", "author-a"))!;
        var reopened = (await service.ReopenVersionAsync(v1.ItemId, v1.VersionId, "author-b"))!;
        var current = (await service.GetDraftAsync(first.DraftId))!;
        await service.UpdateDraftAsync(first.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = current.PackageKey,
            WorkspaceId = current.WorkspaceId,
            OwnerId = current.OwnerId,
            Envelope = BuildEnvelope("POPULATION > 1000", "content.parcels"),
            Generation = current.Generation,
            ActorId = "author-a",
        });
        var v2 = (await service.SaveDraftAsVersionAsync(first.DraftId, "v2", "author-a"))!;

        var conflict = await Assert.ThrowsAsync<StudioVersionBaseConflictException>(
            () => service.SaveDraftAsVersionAsync(reopened.DraftId, "v3", "author-b"));

        Assert.Equal(v2.VersionId, conflict.CurrentVersionId);
        Assert.Equal(v2.VersionId, (await service.GetPointersAsync(v1.ItemId))!.CurrentVersionId);
        Assert.Equal(2, (await service.ListVersionsAsync(v1.ItemId)).Count);
        var v3 = await service.SaveDraftAsVersionAsync(first.DraftId, "v3", "author-a");
        Assert.Equal(3, v3!.VersionNumber);
    }

    [UnitTest]
    public async Task SaveDraftAsVersion_ReopenOlderVersionWhenNewerIsCurrent_SucceedsAsNextVersion()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var first = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "reopen-older-app",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "author-a",
        });
        var v1 = (await service.SaveDraftAsVersionAsync(first.DraftId, "v1", "author-a"))!;
        var current = (await service.GetDraftAsync(first.DraftId))!;
        await service.UpdateDraftAsync(first.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = current.PackageKey,
            WorkspaceId = current.WorkspaceId,
            OwnerId = current.OwnerId,
            Envelope = BuildEnvelope("POPULATION > 1000", "content.parcels"),
            Generation = current.Generation,
            ActorId = "author-a",
        });
        var v2 = (await service.SaveDraftAsVersionAsync(first.DraftId, "v2", "author-a"))!;

        var reopened = (await service.ReopenVersionAsync(v1.ItemId, v1.VersionId, "author-b"))!;
        Assert.Equal(v1.VersionId, reopened.BaseVersionId);
        Assert.Equal(v2.VersionId, reopened.ExpectedCurrentVersionId);

        var edited = (await service.UpdateDraftAsync(reopened.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = reopened.PackageKey,
            WorkspaceId = reopened.WorkspaceId,
            OwnerId = reopened.OwnerId,
            Envelope = BuildEnvelope("POPULATION > 500", "content.parcels"),
            Generation = reopened.Generation,
            ActorId = "author-b",
        }))!;

        var v3 = await service.SaveDraftAsVersionAsync(edited.DraftId, "restored from v1", "author-b");

        Assert.NotNull(v3);
        Assert.Equal(3, v3!.VersionNumber);
        Assert.Equal(v1.VersionId, v3.BaseVersionId);
        Assert.Equal("POPULATION > 500", v3.Envelope.Body!.Value.GetProperty("where").GetString());
        Assert.Equal(v3.VersionId, (await service.GetPointersAsync(v1.ItemId))!.CurrentVersionId);
    }

    [UnitTest]
    public async Task SaveDraftAsVersion_ReopenAndRollback_PreservesImmutableVersions()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });

        var version = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(version);
        Assert.Equal(1, version!.VersionNumber);
        Assert.Equal(StudioPackageValidationStatus.Valid, version.Validation.Status);

        var reopened = await service.ReopenVersionAsync(version.ItemId, version.VersionId, "tester");
        Assert.NotNull(reopened);
        Assert.Equal(version.VersionId, reopened!.BaseVersionId);

        var updated = await service.UpdateDraftAsync(reopened.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = reopened.PackageKey,
            WorkspaceId = reopened.WorkspaceId,
            OwnerId = reopened.OwnerId,
            Envelope = BuildEnvelope("POPULATION > 1000", "content.parcels"),
            Generation = reopened.Generation,
            ActorId = "tester",
        });
        Assert.NotNull(updated);

        var secondVersion = await service.SaveDraftAsVersionAsync(updated!.DraftId, "edited query", "tester");
        Assert.NotNull(secondVersion);
        Assert.Equal(2, secondVersion!.VersionNumber);
        Assert.NotEqual(version.ContentHash, secondVersion.ContentHash);

        var comparison = await service.CompareVersionsAsync(version.ItemId, version.VersionId, secondVersion.VersionId);
        Assert.NotNull(comparison);
        Assert.False(comparison!.ContentEqual);
        Assert.Contains("content", comparison.Changes);

        var publication = await service.CreatePublicationRequestAsync(
            version.ItemId,
            secondVersion.VersionId,
            expectedCurrentVersionId: secondVersion.VersionId,
            intent: null,
            warningAcknowledgement: null,
            actorId: "tester");
        Assert.NotNull(publication);
        Assert.Equal(StudioPublicationRequestStatus.Accepted, publication!.Status);

        var rollback = await service.RollbackAsync(
            version.ItemId,
            version.VersionId,
            StudioRollbackPointer.Both,
            "tester",
            "restore first version");
        Assert.NotNull(rollback);
        Assert.Equal(version.VersionId, rollback!.Pointers.CurrentVersionId);
        Assert.Equal(version.VersionId, rollback.Pointers.PublishedVersionId);

        var original = await service.GetVersionAsync(version.ItemId, version.VersionId);
        Assert.NotNull(original);
        Assert.Equal(version.ContentHash, original!.ContentHash);
        Assert.Equal("1=1", original.Envelope.Body!.Value.GetProperty("where").GetString());
    }

    [UnitTest]
    public async Task SaveDraftAsVersion_WithOnlyValidationTimestampChange_KeepsContentHashStable()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 5, 25, 12, 0, 0, TimeSpan.Zero));
        var service = BuildServiceProvider(timeProvider: timeProvider).GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        var first = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(first);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        var second = await service.SaveDraftAsVersionAsync(draft.DraftId, "second save", "tester");
        Assert.NotNull(second);

        Assert.NotEqual(first!.Validation.GeneratedAt, second!.Validation.GeneratedAt);
        Assert.Equal(first.ContentHash, second.ContentHash);

        var comparison = await service.CompareVersionsAsync(draft.ItemId, first.VersionId, second.VersionId);

        Assert.NotNull(comparison);
        Assert.True(comparison!.ContentEqual);
        Assert.True(comparison.ValidationEqual);
        Assert.DoesNotContain("content", comparison.Changes);
        Assert.DoesNotContain("validation", comparison.Changes);
    }

    [UnitTest]
    public async Task CreatePublicationRequest_WithInvalidIntentOverride_ThrowsWithoutPublishingPointer()
    {
        var provider = BuildServiceProvider();
        var service = provider.GetRequiredService<IStudioPackageLifecycleService>();
        var store = provider.GetRequiredService<IStudioPackageStore>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });
        var version = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(version);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.CreatePublicationRequestAsync(
            version!.ItemId,
            version.VersionId,
            expectedCurrentVersionId: version.VersionId,
            new StudioPublicationIntent { Route = "relative", Visibility = "world" },
            warningAcknowledgement: null,
            actorId: "tester"));

        Assert.Contains("Publication intent is invalid", exception.Message);
        Assert.Contains("route must start with '/'", exception.Message);
        Assert.Contains("visibility must be personal, team, organization, or public", exception.Message);
        var pointers = await store.GetPointersAsync(version!.ItemId);
        Assert.NotNull(pointers);
        Assert.Null(pointers!.PublishedVersionId);
    }

    [UnitTest]
    public async Task CreateDraft_WithNullCollections_CoalescesToEmptyWithoutError()
    {
        // A client sending an explicit JSON null for bindings/dependencies/provenance
        // must be treated identically to omitting them (empty), not persisted as a null
        // collection that later triggers a spurious ArgumentNullException ("source") on
        // the otherwise-successful path.
        var provider = BuildServiceProvider();
        var service = provider.GetRequiredService<IStudioPackageLifecycleService>();

        const string envelopeJson = """
        {
          "family": 0,
          "schemaVersion": "1.0",
          "format": "studio_query_package.v1",
          "bindings": null,
          "dependencies": null,
          "provenance": null,
          "body": {"where":"1=1"}
        }
        """;
        var envelope = JsonSerializer.Deserialize(envelopeJson, StudioJsonContext.Default.StudioPackageEnvelope)!;
        Assert.Null(envelope.Bindings);
        Assert.Null(envelope.Dependencies);
        Assert.Null(envelope.Provenance);

        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = envelope,
            ActorId = "tester",
        });

        // Null collections are coalesced to empty and never persisted as null.
        Assert.NotNull(draft.Envelope.Bindings);
        Assert.NotNull(draft.Envelope.Dependencies);
        Assert.NotNull(draft.Envelope.Provenance);
        Assert.Empty(draft.Envelope.Bindings);
        Assert.Empty(draft.Envelope.Dependencies);
        Assert.Empty(draft.Envelope.Provenance);

        // Behaves like omitted collections: no spurious "must be an array" diagnostics.
        Assert.DoesNotContain(draft.Validation.Diagnostics, d => d.Code == "studio.bindings.array");
        Assert.DoesNotContain(draft.Validation.Diagnostics, d => d.Code == "studio.dependencies.array");
        Assert.DoesNotContain(draft.Validation.Diagnostics, d => d.Code == "studio.provenance.array");
        Assert.Equal(StudioPackageValidationStatus.Valid, draft.Validation.Status);

        // The immutable version sidecar path enumerates these collections; with the null
        // coalesced away it completes without throwing.
        var version = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(version);
        Assert.Empty(version!.Dependencies);
        Assert.Empty(version.Provenance);
    }

    [UnitTest]
    public async Task UpdateDraft_WithNullCollections_CoalescesToEmptyWithoutError()
    {
        var provider = BuildServiceProvider();
        var service = provider.GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });

        const string envelopeJson = """
        {
          "family": 0,
          "schemaVersion": "1.0",
          "format": "studio_query_package.v1",
          "bindings": null,
          "dependencies": null,
          "provenance": null,
          "body": {"where":"POPULATION > 1000"}
        }
        """;
        var envelope = JsonSerializer.Deserialize(envelopeJson, StudioJsonContext.Default.StudioPackageEnvelope)!;

        var updated = await service.UpdateDraftAsync(draft.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = draft.PackageKey,
            WorkspaceId = draft.WorkspaceId,
            OwnerId = draft.OwnerId,
            Envelope = envelope,
            Generation = draft.Generation,
            ActorId = "tester",
        });

        Assert.NotNull(updated);
        Assert.NotNull(updated!.Envelope.Bindings);
        Assert.NotNull(updated.Envelope.Dependencies);
        Assert.NotNull(updated.Envelope.Provenance);
        Assert.Empty(updated.Envelope.Bindings);
        Assert.Empty(updated.Envelope.Dependencies);
        Assert.Empty(updated.Envelope.Provenance);
    }

    [UnitTest]
    public void Validate_WithDuplicateBindingsAndInvalidCrs_ReturnsInvalidDiagnostics()
    {
        var provider = BuildServiceProvider();
        var validator = provider.GetRequiredService<IStudioPackageValidator>();
        var envelope = BuildEnvelope("1=1", "content.parcels") with
        {
            Bindings =
            [
                new StudioPackageBinding { Key = "source", Kind = "content", Ref = "content.parcels", Crs = "EPSG:4326" },
                new StudioPackageBinding { Key = "source", Kind = "content", Ref = "content.buildings", Crs = "EPSG:abc" },
            ],
        };

        var validation = validator.Validate(envelope);

        Assert.Equal(StudioPackageValidationStatus.Invalid, validation.Status);
        Assert.Contains(validation.Diagnostics, d => d.Code == "studio.binding.key.duplicate");
        Assert.Contains(validation.Diagnostics, d => d.Code == "studio.binding.crs.invalid");
    }

    [UnitTest]
    public void Validate_WithMissingOrMismatchedFormat_ReturnsInvalidDiagnostics()
    {
        var provider = BuildServiceProvider();
        var validator = provider.GetRequiredService<IStudioPackageValidator>();

        var missing = validator.Validate(BuildEnvelope("1=1", "content.parcels") with { Format = null });
        var mismatched = validator.Validate(BuildEnvelope("1=1", "content.parcels") with { Format = "wrong" });

        Assert.Equal(StudioPackageValidationStatus.Invalid, missing.Status);
        Assert.Contains(missing.Diagnostics, d => d.Code == "studio.format.required");
        Assert.Equal(StudioPackageValidationStatus.Invalid, mismatched.Status);
        Assert.Contains(mismatched.Diagnostics, d => d.Code == "studio.format.unsupported");
    }

    [UnitTest]
    public async Task UpdateDraft_WithConflictingPackageKey_ThrowsConflict()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var first = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });
        var second = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "buildings-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.buildings"),
            ActorId = "tester",
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateDraftAsync(
            second.DraftId,
            new UpdateStudioPackageDraftCommand
            {
                PackageKey = first.PackageKey,
                WorkspaceId = second.WorkspaceId,
                OwnerId = second.OwnerId,
                Envelope = BuildEnvelope("1=1", "content.buildings"),
                Generation = second.Generation,
                ActorId = "tester",
            }));

        Assert.Equal("Studio package key conflicts with an existing content item.", exception.Message);
    }

    [UnitTest]
    public async Task UpdateDraft_WithStaleGeneration_ThrowsConflict()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });

        var updated = await service.UpdateDraftAsync(
            draft.DraftId,
            new UpdateStudioPackageDraftCommand
            {
                PackageKey = draft.PackageKey,
                WorkspaceId = draft.WorkspaceId,
                OwnerId = draft.OwnerId,
                Envelope = BuildEnvelope("POPULATION > 1000", "content.parcels"),
                Generation = draft.Generation,
                ActorId = "tester",
            });
        Assert.NotNull(updated);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateDraftAsync(
            draft.DraftId,
            new UpdateStudioPackageDraftCommand
            {
                PackageKey = draft.PackageKey,
                WorkspaceId = draft.WorkspaceId,
                OwnerId = draft.OwnerId,
                Envelope = BuildEnvelope("POPULATION > 5000", "content.parcels"),
                Generation = draft.Generation,
                ActorId = "tester",
            }));

        Assert.Equal("Stale draft generation; refresh and retry.", exception.Message);
    }

    [UnitTest]
    public async Task CompareVersions_WithReorderedDependenciesAndProvenance_DoesNotReportSetChanges()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope(
                "1=1",
                [
                    new StudioPackageDependency { Kind = "content-item", Ref = "content.parcels", VersionId = "v1" },
                    new StudioPackageDependency { Kind = "content-item", Ref = "content.zoning", VersionId = "v3" },
                ],
                [
                    new StudioProvenanceRef { Kind = "prompt", Ref = "prompt-1", Rel = "generated-by" },
                    new StudioProvenanceRef { Kind = "tool", Ref = "builder", Rel = "assisted-by", ActorId = "tester" },
                ]),
            ActorId = "tester",
        });
        var first = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(first);

        var currentDraft = await service.GetDraftAsync(draft.DraftId);
        Assert.NotNull(currentDraft);
        var updated = await service.UpdateDraftAsync(
            draft.DraftId,
            new UpdateStudioPackageDraftCommand
            {
                PackageKey = draft.PackageKey,
                WorkspaceId = draft.WorkspaceId,
                OwnerId = draft.OwnerId,
                Envelope = BuildEnvelope(
                    "1=1",
                    [
                        new StudioPackageDependency { Kind = "content-item", Ref = "content.zoning", VersionId = "v3" },
                        new StudioPackageDependency { Kind = "content-item", Ref = "content.parcels", VersionId = "v1" },
                    ],
                    [
                        new StudioProvenanceRef { Kind = "tool", Ref = "builder", Rel = "assisted-by", ActorId = "tester" },
                        new StudioProvenanceRef { Kind = "prompt", Ref = "prompt-1", Rel = "generated-by" },
                    ]),
                Generation = currentDraft!.Generation,
                ActorId = "tester",
            });
        Assert.NotNull(updated);
        var second = await service.SaveDraftAsVersionAsync(draft.DraftId, "reordered refs", "tester");
        Assert.NotNull(second);

        var comparison = await service.CompareVersionsAsync(draft.ItemId, first!.VersionId, second!.VersionId);

        Assert.NotNull(comparison);
        Assert.True(comparison!.DependenciesEqual);
        Assert.True(comparison.ProvenanceEqual);
        Assert.DoesNotContain("dependencies", comparison.Changes);
        Assert.DoesNotContain("provenance", comparison.Changes);
    }

    [UnitTest]
    public async Task ListContentItems_FiltersByFamilyOwnerAndState_OrdersByUpdatedAtDescWithIdTiebreak()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var service = BuildServiceProvider(timeProvider: timeProvider).GetRequiredService<IStudioPackageLifecycleService>();

        // Dashboard is envelope-validated only (no family-specific body shape), so the generic
        // `{"where":"1=1"}` body from BuildEnvelope stays valid and the publication request
        // below is accepted rather than rejected.
        var dashboardDraft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-dashboard",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels") with { Family = StudioPackageFamily.Dashboard, Format = "studio_dashboard_package.v1" },
            ActorId = "alice",
        });
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        var dashboardVersion = await service.SaveDraftAsVersionAsync(dashboardDraft.DraftId, "first save", "alice");
        Assert.NotNull(dashboardVersion);
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        var publication = await service.CreatePublicationRequestAsync(
            dashboardVersion!.ItemId,
            dashboardVersion.VersionId,
            expectedCurrentVersionId: dashboardVersion.VersionId,
            intent: null,
            warningAcknowledgement: null,
            actorId: "alice");
        Assert.NotNull(publication);
        Assert.Equal(StudioPublicationRequestStatus.Accepted, publication!.Status);

        timeProvider.Advance(TimeSpan.FromMinutes(1));
        var queryDraft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            WorkspaceId = "studio",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "bob",
        });

        var familyFiltered = await service.ListContentItemsAsync(new StudioContentItemQuery
        {
            Families = [StudioPackageFamily.Dashboard],
        });
        Assert.Single(familyFiltered.Items);
        Assert.Equal(dashboardVersion.ItemId, familyFiltered.Items[0].ItemId);
        Assert.Equal(StudioContentItemState.Published, familyFiltered.Items[0].State);

        var ownerFiltered = await service.ListContentItemsAsync(new StudioContentItemQuery { OwnerId = "bob" });
        Assert.Single(ownerFiltered.Items);
        Assert.Equal(queryDraft.ItemId, ownerFiltered.Items[0].ItemId);
        Assert.Equal(StudioContentItemState.Draft, ownerFiltered.Items[0].State);

        var stateFiltered = await service.ListContentItemsAsync(new StudioContentItemQuery
        {
            States = [StudioContentItemState.Draft],
        });
        Assert.Single(stateFiltered.Items);
        Assert.Equal(queryDraft.ItemId, stateFiltered.Items[0].ItemId);

        var all = await service.ListContentItemsAsync(new StudioContentItemQuery { Limit = 25 });
        Assert.Equal(2, all.Total);
        Assert.Equal(2, all.Items.Count);
        // Most recently updated (bob's query item) first.
        Assert.Equal(queryDraft.ItemId, all.Items[0].ItemId);
        Assert.Equal(dashboardVersion.ItemId, all.Items[1].ItemId);
        Assert.Null(all.NextCursor);
    }

    [UnitTest]
    public async Task ListContentItems_WithPageSizeOne_PagesThroughAllItemsViaNextCursor()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var first = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "item-a",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });
        var second = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "item-b",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });

        var page1 = await service.ListContentItemsAsync(new StudioContentItemQuery { Limit = 1 });
        Assert.Single(page1.Items);
        Assert.Equal(2, page1.Total);
        Assert.NotNull(page1.NextCursor);

        var page2 = await service.ListContentItemsAsync(new StudioContentItemQuery { Limit = 1, Cursor = page1.NextCursor });
        Assert.Single(page2.Items);
        Assert.Null(page2.NextCursor);

        var seen = new[] { page1.Items[0].ItemId, page2.Items[0].ItemId };
        Assert.Contains(first.ItemId, seen);
        Assert.Contains(second.ItemId, seen);
        Assert.NotEqual(page1.Items[0].ItemId, page2.Items[0].ItemId);
    }

    [UnitTest]
    public async Task ListDrafts_FiltersByOwnerAndSearchTerm()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "parcels-query",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            OwnerId = "alice",
            ActorId = "alice",
        });
        await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "buildings-query",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            OwnerId = "bob",
            ActorId = "bob",
        });

        var ownerFiltered = await service.ListDraftsAsync(new StudioPackageDraftQuery { OwnerId = "alice" });
        Assert.Single(ownerFiltered.Items);
        Assert.Equal("parcels-query", ownerFiltered.Items[0].PackageKey);

        var searchFiltered = await service.ListDraftsAsync(new StudioPackageDraftQuery { SearchTerm = "building" });
        Assert.Single(searchFiltered.Items);
        Assert.Equal("buildings-query", searchFiltered.Items[0].PackageKey);

        var all = await service.ListDraftsAsync(new StudioPackageDraftQuery());
        Assert.Equal(2, all.Total);
    }

    [UnitTest]
    public async Task DeleteDraft_WithNoSavedVersion_RemovesOrphanFromContentItemList()
    {
        // A draft-only item, deleted before any version is ever saved, must not linger as
        // an unopenable orphan in GET /content-items (no draft, no version, nothing to show
        // or open).
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "orphan-query",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });

        var deleted = await service.DeleteDraftAsync(draft.DraftId);
        Assert.True(deleted);

        var items = await service.ListContentItemsAsync(new StudioContentItemQuery());
        Assert.DoesNotContain(items.Items, i => i.ItemId == draft.ItemId);
        Assert.Equal(0, items.Total);

        // The package key must be reusable now that the orphan item is gone.
        var recreated = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "orphan-query",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });
        Assert.NotEqual(draft.ItemId, recreated.ItemId);
    }

    [UnitTest]
    public async Task DeleteDraft_AfterVersionSaved_KeepsContentItemListed()
    {
        // A draft deleted after its content was saved as a version must not remove the item:
        // the item has openable history (the saved version) even with no remaining draft.
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "kept-query",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
            ActorId = "tester",
        });
        var version = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(version);

        var deleted = await service.DeleteDraftAsync(draft.DraftId);
        Assert.True(deleted);

        var items = await service.ListContentItemsAsync(new StudioContentItemQuery());
        var row = Assert.Single(items.Items, i => i.ItemId == draft.ItemId);
        Assert.Equal(StudioContentItemState.Current, row.State);

        // Reopen semantics: a new draft on the existing item must still be possible after the
        // original draft was deleted, and must not be treated as creating a fresh item.
        var reopened = await service.ReopenVersionAsync(version!.ItemId, version.VersionId, "tester");
        Assert.NotNull(reopened);
        Assert.Equal(draft.ItemId, reopened!.ItemId);
    }

    [UnitTest]
    public void PackageFamilyCapabilities_AdvertisesAllFamiliesAndLifecycleOperations()
    {
        var service = BuildServiceProvider().GetRequiredService<IStudioPackageLifecycleService>();

        var capabilities = service.GetCapabilities();

        Assert.False(capabilities.Durable);
        Assert.Equal(10, capabilities.Families.Count);
        Assert.All(capabilities.Families, family => Assert.True(family.GovernsStudioRoutes));
        Assert.Contains(capabilities.Families, f =>
            f.Family == StudioPackageFamily.Map &&
            f.Format == "honua_map.v1" &&
            f.SupportedOperations.Contains(StudioPackageOperation.ContentVersionCreate));
        Assert.Contains(capabilities.Families, f =>
            f.Family == StudioPackageFamily.Etl &&
            f.Limitations.Contains("family-specific deep validation is deferred; envelope validation is active"));
    }

    [UnitTest]
    public async Task ReadAndDeleteLifecycleActivities_CoverStoreWork()
    {
        var store = new BlockingStudioPackageStore();
        var service = BuildServiceProvider(store).GetRequiredService<IStudioPackageLifecycleService>();
        var draftId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        using var activityScope = new Activity(nameof(ReadAndDeleteLifecycleActivities_CoverStoreWork))
            .SetIdFormat(ActivityIdFormat.W3C)
            .Start();
        var stoppedActivities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == StudioPackageLifecycleService.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stoppedActivities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        _ = await AssertActivityCoversBlockedStoreCallAsync(
            store,
            stoppedActivities,
            nameof(IStudioPackageStore.GetDraftAsync),
            "studio.package.draft.get",
            () => service.GetDraftAsync(draftId));
        _ = await AssertActivityCoversBlockedStoreCallAsync(
            store,
            stoppedActivities,
            nameof(IStudioPackageStore.DeleteDraftAsync),
            "studio.package.draft.delete",
            () => service.DeleteDraftAsync(draftId));
        _ = await AssertActivityCoversBlockedStoreCallAsync(
            store,
            stoppedActivities,
            nameof(IStudioPackageStore.ListVersionsAsync),
            "studio.package.version.list",
            () => service.ListVersionsAsync(itemId));
        _ = await AssertActivityCoversBlockedStoreCallAsync(
            store,
            stoppedActivities,
            nameof(IStudioPackageStore.GetVersionAsync),
            "studio.package.version.get",
            () => service.GetVersionAsync(itemId, versionId));
    }

    // The in-memory store must apply the approval's expected current version
    // as a compare-and-set inside the same lock that moves the published pointer.
    [UnitTest]
    public async Task CreatePublicationRequest_CurrentPointerMovedAfterValidation_ThrowsPointerConflict()
    {
        var store = new InMemoryStudioPackageStore();
        var service = BuildServiceProvider(store).GetRequiredService<IStudioPackageLifecycleService>();
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "publication-cas",
            WorkspaceId = "studio",
            OwnerId = "tester",
            ActorId = "tester",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
        });
        var approved = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(approved);

        // The draft saved here is what a concurrent author lands between validation and actuation.
        var reopened = await service.ReopenVersionAsync(approved!.ItemId, approved.VersionId, "tester");
        Assert.NotNull(reopened);
        var updated = await service.UpdateDraftAsync(reopened!.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = reopened.PackageKey,
            WorkspaceId = reopened.WorkspaceId,
            OwnerId = reopened.OwnerId,
            Envelope = BuildEnvelope("POPULATION > 1000", "content.parcels"),
            Generation = reopened.Generation,
            ActorId = "tester",
        });
        Assert.NotNull(updated);
        var superseding = await service.SaveDraftAsVersionAsync(updated!.DraftId, "second save", "tester");
        Assert.NotNull(superseding);

        var conflict = await Assert.ThrowsAsync<StudioPublicationPointerConflictException>(
            () => service.CreatePublicationRequestAsync(
                approved.ItemId,
                approved.VersionId,
                expectedCurrentVersionId: approved.VersionId,
                intent: null,
                warningAcknowledgement: null,
                actorId: "tester"));

        Assert.Equal(approved.ItemId, conflict.ItemId);
        Assert.Equal(approved.VersionId, conflict.ExpectedCurrentVersionId);
        Assert.Equal(superseding!.VersionId, conflict.ActualCurrentVersionId);
        var pointers = await store.GetPointersAsync(approved.ItemId);
        Assert.NotNull(pointers);
        Assert.Null(pointers!.PublishedVersionId);
        Assert.Equal(superseding.VersionId, pointers.CurrentVersionId);
    }

    [UnitTest]
    public async Task CreatePublicationRequest_RouteClaimedByAnotherItem_ThrowsRouteConflict()
    {
        var store = new InMemoryStudioPackageStore();
        var service = BuildServiceProvider(store).GetRequiredService<IStudioPackageLifecycleService>();
        var intent = new StudioPublicationIntent { Route = "/maps/shared", Visibility = "organization" };
        var owner = await SaveVersionAsync(service, "publication-owner");

        var first = await service.CreatePublicationRequestAsync(
            owner.ItemId,
            owner.VersionId,
            expectedCurrentVersionId: owner.VersionId,
            intent,
            warningAcknowledgement: null,
            actorId: "tester");
        Assert.NotNull(first);

        var republish = await service.CreatePublicationRequestAsync(
            owner.ItemId,
            owner.VersionId,
            expectedCurrentVersionId: owner.VersionId,
            intent,
            warningAcknowledgement: null,
            actorId: "tester");
        Assert.NotNull(republish);
        Assert.Equal(owner.ItemId, republish!.ItemId);

        var other = await SaveVersionAsync(service, "publication-other");
        var conflict = await Assert.ThrowsAsync<StudioPublicationRouteConflictException>(
            () => service.CreatePublicationRequestAsync(
                other.ItemId,
                other.VersionId,
                expectedCurrentVersionId: other.VersionId,
                intent,
                warningAcknowledgement: null,
                actorId: "tester"));

        Assert.Equal("/maps/shared", conflict.Route);
        Assert.Equal(other.ItemId, conflict.ItemId);
        Assert.Equal(owner.ItemId, conflict.OwningItemId);
        var governing = await service.GetActivePublicationRequestByRouteAsync("/maps/shared");
        Assert.NotNull(governing);
        Assert.Equal(owner.ItemId, governing!.ItemId);
        var otherPointers = await store.GetPointersAsync(other.ItemId);
        Assert.NotNull(otherPointers);
        Assert.Null(otherPointers!.PublishedVersionId);
    }

    // A form (or analysis) publish goes to the family bridge. A native
    // Studio item that already owns the route must not reject that request.
    [UnitTest]
    public async Task CreatePublicationRequest_BridgedFamily_PublishesDespiteNativeRouteOwner()
    {
        var store = new InMemoryStudioPackageStore();
        var bridge = new SingleItemFamilyBridge(StudioPackageFamily.Form);
        var service = BuildServiceProvider(
                store,
                bridgeCatalog: new StudioFamilyPersistenceBridgeCatalog([bridge]))
            .GetRequiredService<IStudioPackageLifecycleService>();
        var capabilities = service.GetCapabilities();
        Assert.True(capabilities.Families.Single(family => family.Family == StudioPackageFamily.Query).GovernsStudioRoutes);
        Assert.False(capabilities.Families.Single(family => family.Family == StudioPackageFamily.Form).GovernsStudioRoutes);

        var intent = new StudioPublicationIntent { Route = "/maps/shared", Visibility = "organization" };
        var owner = await SaveVersionAsync(service, "publication-owner");
        var native = await service.CreatePublicationRequestAsync(
            owner.ItemId,
            owner.VersionId,
            expectedCurrentVersionId: owner.VersionId,
            intent,
            warningAcknowledgement: null,
            actorId: "tester");
        Assert.NotNull(native);

        var bridged = bridge.Seed(intent);
        var published = await service.CreatePublicationRequestAsync(
            bridged.ItemId,
            bridged.VersionId,
            expectedCurrentVersionId: bridged.VersionId,
            intent,
            warningAcknowledgement: null,
            actorId: "tester");

        Assert.NotNull(published);
        Assert.Equal(bridged.ItemId, published!.ItemId);
        Assert.Equal(StudioPublicationRequestStatus.Accepted, published.Status);
        Assert.Null(published.PublicationUrl);
        Assert.Equal(StudioPublishedRoutes.BuildActiveUrl("/maps/shared"), native!.PublicationUrl);
        Assert.Equal(published.RequestId, Assert.Single(bridge.Published).RequestId);
        var governing = await service.GetActivePublicationRequestByRouteAsync("/maps/shared");
        Assert.NotNull(governing);
        Assert.Equal(owner.ItemId, governing!.ItemId);
        Assert.Equal(native.PublicationUrl, governing.PublicationUrl);
        var ownerPointers = await store.GetPointersAsync(owner.ItemId);
        Assert.NotNull(ownerPointers);
        Assert.Equal(owner.VersionId, ownerPointers!.PublishedVersionId);
        var bridgedPointers = await service.GetPointersAsync(bridged.ItemId);
        Assert.NotNull(bridgedPointers);
        Assert.False(bridgedPointers!.GovernsStudioRoutes);
    }

    // A bridge registered for Form does not waive route ownership for a Form
    // that still lives in the inner Studio store. Approval-gated hosts reject that proposal
    // here, rather than accepting it and failing when the inner store actuates.
    [UnitTest]
    public async Task CreatePublicationRequest_InnerItemOfBridgedFamily_StillRejectsRouteConflict()
    {
        var store = new InMemoryStudioPackageStore();
        var unbridged = BuildServiceProvider(store).GetRequiredService<IStudioPackageLifecycleService>();
        var legacyDraft = await unbridged.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "legacy-form",
            WorkspaceId = "studio",
            OwnerId = "tester",
            ActorId = "tester",
            Envelope = BuildEnvelope("1=1", "content.parcels") with
            {
                Family = StudioPackageFamily.Form,
                Format = "studio_form_package.v1",
            },
        });
        var legacy = await unbridged.SaveDraftAsVersionAsync(legacyDraft.DraftId, "saved before the form bridge", "tester");
        Assert.NotNull(legacy);

        var bridge = new SingleItemFamilyBridge(StudioPackageFamily.Form);
        var service = BuildServiceProvider(
                store,
                bridgeCatalog: new StudioFamilyPersistenceBridgeCatalog([bridge]))
            .GetRequiredService<IStudioPackageLifecycleService>();
        var intent = new StudioPublicationIntent { Route = "/maps/shared", Visibility = "organization" };
        var owner = await SaveVersionAsync(service, "publication-owner");
        var native = await service.CreatePublicationRequestAsync(
            owner.ItemId,
            owner.VersionId,
            expectedCurrentVersionId: owner.VersionId,
            intent,
            warningAcknowledgement: null,
            actorId: "tester");
        Assert.NotNull(native);

        var conflict = await Assert.ThrowsAsync<StudioPublicationRouteConflictException>(
            () => service.CreatePublicationRequestAsync(
                legacy!.ItemId,
                legacy.VersionId,
                expectedCurrentVersionId: legacy.VersionId,
                intent,
                warningAcknowledgement: null,
                actorId: "tester"));

        Assert.Equal("/maps/shared", conflict.Route);
        Assert.Equal(legacy.ItemId, conflict.ItemId);
        Assert.Equal(owner.ItemId, conflict.OwningItemId);
        Assert.Empty(bridge.Published);
        var legacyPointers = await service.GetPointersAsync(legacy.ItemId);
        Assert.NotNull(legacyPointers);
        Assert.True(legacyPointers!.GovernsStudioRoutes);
    }

    private static async Task<StudioContentVersion> SaveVersionAsync(
        IStudioPackageLifecycleService service,
        string packageKey)
    {
        var draft = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = packageKey,
            WorkspaceId = "studio",
            OwnerId = "tester",
            ActorId = "tester",
            Envelope = BuildEnvelope("1=1", "content.parcels"),
        });
        var version = await service.SaveDraftAsVersionAsync(draft.DraftId, "first save", "tester");
        Assert.NotNull(version);
        return version!;
    }

    private static ServiceProvider BuildServiceProvider(
        IStudioPackageStore? store = null,
        TimeProvider? timeProvider = null,
        StudioFamilyPersistenceBridgeCatalog? bridgeCatalog = null)
    {
        var services = new ServiceCollection();
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        if (store is not null)
        {
            services.AddSingleton(store);
        }

        if (bridgeCatalog is not null)
        {
            services.AddSingleton(bridgeCatalog);
        }

        services.AddStudioPackageLifecycle();
        return services.BuildServiceProvider();
    }

    private static async Task<T> AssertActivityCoversBlockedStoreCallAsync<T>(
        BlockingStudioPackageStore store,
        ConcurrentQueue<Activity> stoppedActivities,
        string storeOperation,
        string activityName,
        Func<Task<T>> action)
    {
        var parentId = Activity.Current?.Id
            ?? throw new InvalidOperationException("The lifecycle test requires its own parent activity.");
        Assert.Equal(0, CountStopped(stoppedActivities, activityName, parentId));
        store.BlockNext(storeOperation);
        var operation = action();

        try
        {
            await store.WaitForBlockedAsync().ConfigureAwait(false);
            Assert.False(operation.IsCompleted);

            // A second real call emits the same operation from the same source while the
            // first store call stays blocked. It must not affect this parent's assertions.
            using (var unrelatedScope = new Activity("unrelated-lifecycle-call").Start())
            {
                Assert.NotEqual(parentId, unrelatedScope.Id);
                _ = await action().ConfigureAwait(false);
                Assert.Equal(1, CountStopped(stoppedActivities, activityName, unrelatedScope.Id!));
            }

            Assert.False(operation.IsCompleted);
            Assert.Equal(0, CountStopped(stoppedActivities, activityName, parentId));
        }
        finally
        {
            store.ReleaseBlocked();
        }

        var result = await operation.ConfigureAwait(false);
        Assert.Equal(1, CountStopped(stoppedActivities, activityName, parentId));
        return result;
    }

    private static int CountStopped(
        ConcurrentQueue<Activity> stoppedActivities, string activityName, string parentId)
        => stoppedActivities.Count(activity =>
            string.Equals(activity.OperationName, activityName, StringComparison.Ordinal) &&
            string.Equals(activity.ParentId, parentId, StringComparison.Ordinal));

    private static StudioPackageEnvelope BuildEnvelope(string where, string dependencyRef)
        => BuildEnvelope(
            where,
            [
                new StudioPackageDependency
                {
                    Kind = "content-item",
                    Ref = dependencyRef,
                    VersionId = "v1",
                },
            ],
            [
                new StudioProvenanceRef
                {
                    Kind = "prompt",
                    Ref = "prompt-1",
                    Rel = "generated-by",
                },
            ],
            dependencyRef);

    private static StudioPackageEnvelope BuildEnvelope(
        string where,
        IReadOnlyList<StudioPackageDependency> dependencies,
        IReadOnlyList<StudioProvenanceRef> provenance,
        string bindingRef = "content.parcels")
    {
        using var body = JsonDocument.Parse($$"""{"where":"{{where}}"}""");
        return new StudioPackageEnvelope
        {
            Family = StudioPackageFamily.Query,
            SchemaVersion = "1.0",
            Format = "studio_query_package.v1",
            Bindings =
            [
                new StudioPackageBinding
                {
                    Key = "source",
                    Kind = "content",
                    Ref = bindingRef,
                    Crs = "EPSG:4326",
                    Srid = 4326,
                    RequiredPermissions = ["metadata.read"],
                },
            ],
            Dependencies = dependencies,
            Provenance = provenance,
            PublicationIntent = new StudioPublicationIntent { Route = "/studio/parcels", Visibility = "organization" },
            Body = body.RootElement.Clone(),
        };
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset utcNow)
            => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
            => _utcNow;

        public void Advance(TimeSpan value)
            => _utcNow = _utcNow.Add(value);
    }

    private sealed class BlockingStudioPackageStore : IStudioPackageStore
    {
        private readonly object _gate = new();
        private string? _blockedOperation;
        private TaskCompletionSource<bool> _blocked = CreateCompletionSource();
        private TaskCompletionSource<bool> _release = CreateCompletionSource();

        public StudioPackagePersistenceMode PersistenceMode => StudioPackagePersistenceMode.InMemory;

        public void BlockNext(string operation)
        {
            lock (_gate)
            {
                _blockedOperation = operation;
                _blocked = CreateCompletionSource();
                _release = CreateCompletionSource();
            }
        }

        public Task<bool> WaitForBlockedAsync()
            => _blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void ReleaseBlocked()
            => _release.TrySetResult(true);

        public Task<StudioPackageDraft> CreateDraftAsync(
            StudioPackageDraft draft,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioPackageDraft>(new NotSupportedException());

        public async Task<StudioPackageDraft?> GetDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
        {
            await MaybeBlockAsync(nameof(GetDraftAsync)).ConfigureAwait(false);
            return null;
        }

        public Task<StudioDraftRevision?> GetDraftRevisionAsync(Guid draftId, long generation, CancellationToken cancellationToken = default)
            => Task.FromResult<StudioDraftRevision?>(null);

        public Task<IReadOnlyList<StudioDraftRevisionSummary>> ListDraftRevisionsAsync(StudioDraftRevisionQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<StudioDraftRevisionSummary>>([]);

        public Task<StudioPackageDraft?> UpdateDraftAsync(
            StudioPackageDraft draft,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioPackageDraft?>(new NotSupportedException());

        public Task<bool> DeleteDraftAsync(Guid draftId, long expectedGeneration, CancellationToken cancellationToken = default)
            => DeleteDraftAsync(draftId, cancellationToken);

        public async Task<bool> DeleteDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
        {
            await MaybeBlockAsync(nameof(DeleteDraftAsync)).ConfigureAwait(false);
            return true;
        }

        public Task<StudioContentVersion> CreateVersionAsync(
            StudioPackageDraft draft,
            string? changeNote,
            string? actorId,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioContentVersion>(new NotSupportedException());

        public Task<StudioContentVersion> CreateCheckpointVersionAsync(
            StudioPackageDraft draft,
            string? changeNote,
            string? actorId,
            StudioVersionCheckpoint checkpoint,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioContentVersion>(new NotSupportedException());

        public Task<StudioCheckpointedVersion?> GetLatestCheckpointVersionAsync(
            string mapId,
            long afterCursor,
            long throughCursor,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioCheckpointedVersion?>(new NotSupportedException());

        public Task AcknowledgeCheckpointVersionAsync(
            Guid versionId,
            CancellationToken cancellationToken = default)
            => Task.FromException(new NotSupportedException());

        public async Task<IReadOnlyList<StudioContentVersion>> ListVersionsAsync(
            Guid itemId,
            CancellationToken cancellationToken = default)
        {
            await MaybeBlockAsync(nameof(ListVersionsAsync)).ConfigureAwait(false);
            return [];
        }

        public async Task<StudioContentVersion?> GetVersionAsync(
            Guid itemId,
            Guid versionId,
            CancellationToken cancellationToken = default)
        {
            await MaybeBlockAsync(nameof(GetVersionAsync)).ConfigureAwait(false);
            return null;
        }

        public Task<StudioContentItemPointers?> GetPointersAsync(Guid itemId, CancellationToken cancellationToken = default)
            => Task.FromException<StudioContentItemPointers?>(new NotSupportedException());

        public Task<StudioContentItemListResult> ListContentItemsAsync(
            StudioContentItemQuery query,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioContentItemListResult>(new NotSupportedException());

        public Task<StudioPackageDraftListResult> ListDraftsAsync(
            StudioPackageDraftQuery query,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioPackageDraftListResult>(new NotSupportedException());

        public Task<StudioPublicationRequest> CreatePublicationRequestAsync(
            StudioPublicationRequest request,
            Guid? expectedCurrentVersionId,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioPublicationRequest>(new NotSupportedException());

        public Task<StudioPublicationRequest?> GetPublicationRequestAsync(
            Guid itemId,
            Guid versionId,
            Guid requestId,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioPublicationRequest?>(new NotSupportedException());

        public Task<StudioPublicationRequest?> GetActivePublicationRequestByRouteAsync(
            string route,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioPublicationRequest?>(new NotSupportedException());

        public Task<StudioRollbackRequest> RollbackAsync(
            Guid itemId,
            Guid targetVersionId,
            StudioRollbackPointer target,
            string? actorId,
            string? reason,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioRollbackRequest>(new NotSupportedException());

        private static TaskCompletionSource<bool> CreateCompletionSource()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task MaybeBlockAsync(string operation)
        {
            TaskCompletionSource<bool>? blocked;
            TaskCompletionSource<bool>? release;
            lock (_gate)
            {
                if (!string.Equals(_blockedOperation, operation, StringComparison.Ordinal))
                {
                    return;
                }

                _blockedOperation = null;
                blocked = _blocked;
                release = _release;
            }

            blocked.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
        }
    }

    private sealed class SingleItemFamilyBridge : IStudioFamilyPersistenceBridge
    {
        private StudioContentVersion? _version;

        public SingleItemFamilyBridge(StudioPackageFamily family) => Family = family;

        public List<StudioPublicationRequest> Published { get; } = [];

        public StudioPackageFamily Family { get; }

        public string Format => "native-format.v1";

        public bool PublishSupported => true;

        public IReadOnlyList<StudioPackageOperation> SupportedOperations { get; } =
            [StudioPackageOperation.PublishRequestCreate];

        public IReadOnlyList<string> Limitations { get; } = ["test bridge"];

        public StudioContentVersion Seed(StudioPublicationIntent intent)
        {
            var itemId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            _version = new StudioContentVersion
            {
                ItemId = itemId,
                PackageKey = "bridged-form",
                VersionId = versionId,
                VersionNumber = 1,
                ContentHash = "bridged-hash",
                Envelope = new StudioPackageEnvelope
                {
                    Family = Family,
                    SchemaVersion = "1.0",
                    Format = Format,
                    PublicationIntent = intent,
                },
                Validation = StudioValidationSummary.NotValidated,
                CreatedAt = DateTimeOffset.UnixEpoch,
            };
            return _version;
        }

        public Task<IReadOnlyList<StudioContentItemSummary>> ListItemSummariesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<StudioContentItemSummary>>([]);

        public Task<StudioContentItemPointers?> GetPointersAsync(Guid itemId, CancellationToken cancellationToken = default)
            => Task.FromResult(_version is { } version && version.ItemId == itemId
                ? new StudioContentItemPointers
                {
                    ItemId = itemId,
                    CurrentVersionId = version.VersionId,
                }
                : null);

        public Task<IReadOnlyList<StudioContentVersion>> ListVersionsAsync(Guid itemId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<StudioContentVersion>>(
                _version is { } version && version.ItemId == itemId ? [version] : []);

        public Task<StudioContentVersion?> GetVersionAsync(Guid itemId, Guid versionId, CancellationToken cancellationToken = default)
            => Task.FromResult(_version is { } version && version.ItemId == itemId && version.VersionId == versionId
                ? version
                : null);

        public Task<StudioContentVersion> SaveVersionAsync(
            StudioPackageDraft draft,
            string? changeNote,
            string? actorId,
            CancellationToken cancellationToken = default)
            => Task.FromException<StudioContentVersion>(new NotSupportedException());

        public Task<StudioPublicationRequest> PublishAsync(StudioPublicationRequest request, CancellationToken cancellationToken = default)
        {
            Published.Add(request);
            return Task.FromResult(request);
        }
    }
}
