// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Studio;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.Db.Postgres.Features.Studio;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;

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
            var (store, service) = CreateLifecycle(schema);
            var created = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
            {
                PackageKey = "pg-preview-readonly",
                WorkspaceId = "studio",
                OwnerId = "owner-a",
                ActorId = "author-a",
                Envelope = BuildEnvelope("1=1"),
            });

            var plan = (await service.PreviewPlanAsync(created.DraftId, "reviewer-b"))!;
            plan.Synchronous.Should().BeTrue();
            plan.RequiresJob.Should().BeFalse();
            plan.Validation.Status.Should().Be(StudioPackageValidationStatus.Valid);

            var reloaded = (await store.GetDraftAsync(created.DraftId))!;
            reloaded.Generation.Should().Be(created.Generation);
            reloaded.UpdatedBy.Should().Be("author-a");
            reloaded.UpdatedAt.Should().BeCloseTo(created.UpdatedAt, TimeSpan.FromMicroseconds(1));
            reloaded.Validation.GeneratedAt.Should().BeCloseTo(created.Validation.GeneratedAt!.Value, TimeSpan.FromMicroseconds(1));
            (await store.ListDraftRevisionsAsync(new(created.DraftId))).Should().BeEmpty();
            (await service.PreviewPlanAsync(Guid.NewGuid(), "reviewer-b")).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task RestoreDraftRevisionAsync_RestoresStyledRemovedLayerPreservesIdentityAndGuardsConcurrency()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("StudioRevisionRestore");
        try
        {
            await EnsureStudioTablesAsync(schema);
            var (store, service) = CreateLifecycle(schema, "tenant-a");
            var (created, savedVersion, afterSave, removedLayer, styledEnvelope) = await SeedStyledDraftForRestoreAsync(service);

            var restored = (await service.RestoreDraftRevisionAsync(new RestoreStudioDraftRevisionCommand
            {
                DraftId = created.DraftId,
                TargetGeneration = afterSave.Generation,
                ExpectedGeneration = removedLayer.Generation,
                ActorId = "undo-actor",
            }))!;

            restored.Generation.Should().Be(removedLayer.Generation + 1);
            restored.ItemId.Should().Be(created.ItemId);
            restored.OwnerId.Should().Be("owner-a");
            restored.TenantId.Should().Be("tenant-a");
            restored.WorkspaceId.Should().Be("ws-build");
            restored.BaseVersionId.Should().Be(created.BaseVersionId);
            restored.UpdatedBy.Should().Be("undo-actor");
            JsonElement.DeepEquals(restored.Envelope.Body!.Value, styledEnvelope.Body!.Value).Should().BeTrue();
            (await service.GetPointersAsync(created.ItemId))!.CurrentVersionId.Should().Be(savedVersion.VersionId);

            await AssertRestoreGuardsAndRefusalsAsync(store, service, restored);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private (PostgresStudioPackageStore Store, StudioPackageLifecycleService Service) CreateLifecycle(
        string schema,
        string? tenantId = null)
    {
        var store = new PostgresStudioPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
        var registry = new StudioPackageFamilyRegistry(store);
        var tenantContext = tenantId is null ? null : CreateTenantContext(tenantId);
        var service = new StudioPackageLifecycleService(
            store, registry, new StudioPackageValidator(registry, TimeProvider.System), TimeProvider.System,
            tenantContext: tenantContext);
        return (store, service);
    }

    private static async Task<(StudioPackageDraft Created, StudioContentVersion Saved, StudioPackageDraft AfterSave, StudioPackageDraft Removed, StudioPackageEnvelope Styled)>
        SeedStyledDraftForRestoreAsync(StudioPackageLifecycleService service)
    {
        var styled = BuildCompositionRevisionEnvelope();
        var created = await service.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "styled-undo-map",
            WorkspaceId = "ws-build",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            BaseVersionId = Guid.NewGuid(),
            Envelope = styled,
        });
        var saved = (await service.SaveDraftAsVersionAsync(created.DraftId, "baseline", "owner-a"))!;
        var afterSave = (await service.GetDraftAsync(created.DraftId))!;
        var removed = (await service.UpdateDraftAsync(created.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = "styled-undo-map",
            WorkspaceId = "ws-build",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Generation = afterSave.Generation,
            Envelope = BuildEnvelope("layer-removed"),
        }))!;
        return (created, saved, afterSave, removed, styled);
    }

    private static async Task AssertRestoreGuardsAndRefusalsAsync(
        PostgresStudioPackageStore store,
        StudioPackageLifecycleService service,
        StudioPackageDraft restored)
    {
        var staleGeneration = restored.Generation - 1;
        var targetGeneration = restored.Generation - 2;
        await service.Invoking(s => s.RestoreDraftRevisionAsync(new RestoreStudioDraftRevisionCommand
            { DraftId = restored.DraftId, TargetGeneration = targetGeneration, ExpectedGeneration = staleGeneration, ActorId = "raced-actor" }))
            .Should().ThrowAsync<InvalidOperationException>();
        await service.Invoking(s => s.RestoreDraftRevisionAsync(new RestoreStudioDraftRevisionCommand
            { DraftId = restored.DraftId, TargetGeneration = 99, ExpectedGeneration = restored.Generation, ActorId = "undo-actor" }))
            .Should().ThrowAsync<KeyNotFoundException>();

        (await store.GetDraftAsync(restored.DraftId))!.Generation.Should().Be(restored.Generation);
        (await store.ListDraftRevisionsAsync(new(restored.DraftId))).Should().Contain(r => r.Generation == staleGeneration);
        await AssertCrossOwnerAndCrossTenantRefusalAsync(restored);
    }

    private static async Task AssertCrossOwnerAndCrossTenantRefusalAsync(StudioPackageDraft draft)
    {
        var evaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        var scopeAuthorizer = Substitute.For<IOperatorScopeAuthorizer>();
        scopeAuthorizer.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorResourceType>(), Arg.Any<OperatorOperation>())
            .Returns(OperatorScopeDecision.Allowed());
        var endUserOptions = new StaticMonitor<StudioEndUserAuthorizationOptions>(new() { Enabled = true });
        var adminOptions = new StaticMonitor<AdminRoleOptions>(new());
        var tenantIsolation = new StaticMonitor<TenantIsolationOptions>(new() { Enabled = true });

        var sameTenantAuth = new StudioAuthorizationService(
            evaluator, scopeAuthorizer, endUserOptions, adminOptions, CreateTenantContext("tenant-a"), tenantIsolation);
        var otherUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "other-user")], "test"));
        (await sameTenantAuth.AuthorizeAsync(
                otherUser, "other-user", StudioAuthorizationOperation.ReadDraft, draft.OwnerId, draft.TenantId, resourceId: draft.DraftId.ToString("D")))
            .IsAllowed.Should().BeFalse();

        var otherTenantAuth = new StudioAuthorizationService(
            evaluator, scopeAuthorizer, endUserOptions, adminOptions, CreateTenantContext("tenant-b"), tenantIsolation);
        var ownerInOtherTenant = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner-a")], "test"));
        (await otherTenantAuth.AuthorizeAsync(
                ownerInOtherTenant, "owner-a", StudioAuthorizationOperation.UpdateDraft, draft.OwnerId, draft.TenantId, resourceId: draft.DraftId.ToString("D")))
            .IsAllowed.Should().BeFalse();
    }

    private static ITenantContext CreateTenantContext(string tenantId)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        tenant.Source.Returns(TenantContextSource.Claim);
        return tenant;
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
