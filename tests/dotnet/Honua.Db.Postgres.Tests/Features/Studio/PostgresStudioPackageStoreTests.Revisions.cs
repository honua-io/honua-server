// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.Db.Postgres.Features.Studio;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Studio;

public sealed partial class PostgresStudioPackageStoreTests
{
    [IntegrationTest]
    public async Task UpdateDraftAsync_ArchivesPriorEnvelopeInTheSameTransaction()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("StudioDraftRevisions");
        try
        {
            await EnsureStudioTablesAsync(schema);
            var store = new PostgresStudioPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var draft = await store.CreateDraftAsync(BuildDraft("original", "revision-map"));
            await store.UpdateDraftAsync(draft with { Envelope = BuildEnvelope("changed") });

            await using var connection = await fixture.GetConnectionAsync(schema);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT envelope->'body'->>'where'
                FROM "{schema}".studio_draft_revisions
                WHERE draft_id = @draft AND generation = 1
                """;
            command.Parameters.AddWithValue("@draft", draft.DraftId);
            (await command.ExecuteScalarAsync()).Should().Be("original");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task UpdateDraftAsync_RevisionsRoundTripAcrossStoresAndCascadeOnDelete()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("StudioRevisionRoundTrip");
        try
        {
            await EnsureStudioTablesAsync(schema);
            var store = new PostgresStudioPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var original = BuildCompositionRevisionEnvelope();
            var draft = await store.CreateDraftAsync(BuildDraft("original", "revision-round-trip") with { Envelope = original });
            var changed = (await store.UpdateDraftAsync(draft with { Envelope = BuildEnvelope("removed") }))!;
            var freshStore = new PostgresStudioPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var revision = (await freshStore.GetDraftRevisionAsync(draft.DraftId, draft.Generation))!;
            JsonElement.DeepEquals(JsonSerializer.SerializeToElement(original), JsonSerializer.SerializeToElement(revision.Envelope))
                .Should().BeTrue();
            revision.UpdatedBy.Should().Be(draft.UpdatedBy);
            revision.UpdatedAt.Should().BeCloseTo(draft.UpdatedAt, TimeSpan.FromMicroseconds(1));
            var restored = (await freshStore.UpdateDraftAsync(changed with { Envelope = revision.Envelope }))!;
            restored.Generation.Should().Be(3);
            JsonElement.DeepEquals(restored.Envelope.Body!.Value, original.Body!.Value).Should().BeTrue();
            await AssertRevisionPagesAsync(freshStore, draft.DraftId);
            (await freshStore.GetDraftRevisionAsync(Guid.NewGuid(), draft.Generation)).Should().BeNull();
            await freshStore.Invoking(s => s.UpdateDraftAsync(draft)).Should().ThrowAsync<InvalidOperationException>();
            (await freshStore.ListDraftRevisionsAsync(new(draft.DraftId))).Should().HaveCount(2);
            await freshStore.DeleteDraftAsync(draft.DraftId, restored.Generation);
            (await freshStore.ListDraftRevisionsAsync(new(draft.DraftId))).Should().BeEmpty();
            (await freshStore.GetDraftRevisionAsync(draft.DraftId, 1)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static StudioPackageEnvelope BuildCompositionRevisionEnvelope() => BuildEnvelope("original") with
    {
        Body = JsonSerializer.SerializeToElement(new
        {
            maps = new[] { new { id = "map", layerIds = new[] { "roads", "parcels" } } },
            layers = new[] { new { id = "roads", sourceId = "source", styleId = "styled" } },
            sources = new[] { new { id = "source", bindingKey = "roads" } },
            styles = new[] { new { id = "styled", color = "#001122" } },
        }),
    };

    private static async Task AssertRevisionPagesAsync(PostgresStudioPackageStore store, Guid draftId)
    {
        var page = await store.ListDraftRevisionsAsync(new(draftId, Limit: 1));
        page.Should().ContainSingle().Which.Generation.Should().Be(2);
        (await store.ListDraftRevisionsAsync(new(draftId, BeforeGeneration: 2)))
            .Should().ContainSingle().Which.Generation.Should().Be(1);
    }

    [IntegrationTest]
    public async Task UpdateDraftAsync_FailedItemUpsertRollsBackRevisionAndDraft()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("StudioRevisionRollback");
        try
        {
            await EnsureStudioTablesAsync(schema);
            var store = new PostgresStudioPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var draft = await store.CreateDraftAsync(BuildDraft("original", "revision-rollback"));
            await fixture.ExecuteAsync($"""
                ALTER TABLE "{schema}".studio_content_items
                ADD CONSTRAINT reject_revision_key CHECK (package_key <> 'reject-revision');
                """);
            await store.Invoking(s => s.UpdateDraftAsync(draft with { PackageKey = "reject-revision" }))
                .Should().ThrowAsync<Npgsql.PostgresException>();
            (await store.GetDraftAsync(draft.DraftId))!.Generation.Should().Be(draft.Generation);
            (await store.ListDraftRevisionsAsync(new(draft.DraftId))).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task PreviewPlanAsync_DoesNotAdvanceGenerationMutateAuditOrArchiveRevision()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("StudioPreviewReadOnly");
        try
        {
            await EnsureStudioTablesAsync(schema);
            var store = new PostgresStudioPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var service = new StudioPackageLifecycleService(
                store,
                new StudioPackageFamilyRegistry(),
                new StudioPackageValidator(TimeProvider.System),
                TimeProvider.System);
            var created = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
            {
                PackageKey = "pg-preview-readonly",
                WorkspaceId = "studio",
                OwnerId = "owner-a",
                ActorId = "author-a",
                Envelope = BuildEnvelope("1=1"),
            });

            var plan = await service.PreviewPlanAsync(created.DraftId, "reviewer-b");

            plan.Should().NotBeNull();
            plan!.Synchronous.Should().BeTrue();
            plan.RequiresJob.Should().BeFalse();
            plan.Validation.Status.Should().Be(StudioPackageValidationStatus.Valid);

            var reloaded = await store.GetDraftAsync(created.DraftId);
            reloaded.Should().NotBeNull();
            reloaded!.Generation.Should().Be(created.Generation);
            reloaded.UpdatedBy.Should().Be("author-a");
            reloaded.UpdatedAt.Should().BeCloseTo(created.UpdatedAt, TimeSpan.FromMicroseconds(1));
            reloaded.Validation.ValidatedAt.Should().BeCloseTo(created.Validation.ValidatedAt, TimeSpan.FromMicroseconds(1));
            (await store.ListDraftRevisionsAsync(new(created.DraftId))).Should().BeEmpty();
            (await service.PreviewPlanAsync(Guid.NewGuid(), "reviewer-b")).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }
}
