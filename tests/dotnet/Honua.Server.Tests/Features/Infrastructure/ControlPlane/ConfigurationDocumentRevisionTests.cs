// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Identity.Domain;
using Honua.Core.Features.RateLimiting.Domain;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed partial class ConfigurationDocumentRevisionTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private const string RateKind = PostgresRateLimitPolicyStore.DocumentKind;

    [IntegrationTest]
    public async Task UpdatePolicyAsync_WarmRingLosesCustody_PreservesRevisionUntilRecovery()
    {
        await using var harness = await CreateHarnessAsync();
        var custody = new SwitchableWrappingKey();
        using var ring = new ManagedKeyRingProtection(custody);
        var documents = harness.CreateConfigurationDocuments(ring);
        var store = new PostgresRateLimitPolicyStore(documents);
        var policy = await store.CreatePolicyAsync(Policy(10));
        var generation = await documents.GetGenerationAsync(default);

        custody.Online = false;
        await Assert.ThrowsAsync<CryptographicException>(() =>
            store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId)));
        (await documents.GetGenerationAsync(default)).Should().Be(generation);
        (await documents.ListRevisionsAsync(Document(policy), default)).Should().ContainSingle();

        custody.Online = true;
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId));
        (await documents.GetGenerationAsync(default)).Should().BeGreaterThan(generation);
        (await store.GetPolicyAsync(policy.PolicyId))!.RequestsPerWindow.Should().Be(20);
    }

    [IntegrationTest]
    public async Task UndoAsync_AfterBadUpdate_RestoresPriorValueAsNewerRevision()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(10));
        (await store.ListPoliciesAsync()).Should().ContainSingle();
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId));
        var documents = harness.CreateConfigurationDocuments();
        var bad = (await documents.ListRevisionsAsync(Document(policy), default))[0];

        var result = await documents.UndoAsync(Undo(Document(policy), bad.RevisionId, DeletedDocumentUndo.Recreate), default);

        result.Outcome.Should().Be(ConfigurationUndoOutcome.Undone);
        result.Revision!.RevisionId.Should().BeGreaterThan(bad.RevisionId);
        result.Revision.Generation.Should().BeGreaterThan(bad.Generation);
        result.Revision.RestoredFrom.Should().Be(bad.RevisionId);
        result.Revision.Change.Should().Be("updated");
        result.Revision.DocumentRevision.Should().Be(3);
        (await store.ListPoliciesAsync()).Should().ContainSingle().Which.RequestsPerWindow.Should().Be(10);
    }

    [IntegrationTest]
    public async Task UndoAsync_AfterLaterChange_IsSupersededAndKeepsTheLaterChange()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(10));
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId));
        var documents = harness.CreateConfigurationDocuments();
        var seen = (await documents.ListRevisionsAsync(Document(policy), default))[0];
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(30, current.PolicyId));

        var result = await documents.UndoAsync(Undo(Document(policy), seen.RevisionId, DeletedDocumentUndo.Recreate), default);

        result.Outcome.Should().Be(ConfigurationUndoOutcome.Superseded);
        (await store.GetPolicyAsync(policy.PolicyId))!.RequestsPerWindow.Should().Be(30);
        (await documents.ListRevisionsAsync(Document(policy), default)).Should().HaveCount(3);
    }

    [IntegrationTest]
    public async Task UndoAsync_OfCreate_DeletesTheDocument()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(10));
        var documents = harness.CreateConfigurationDocuments();
        var created = (await documents.ListRevisionsAsync(Document(policy), default)).Should().ContainSingle().Subject;

        var result = await documents.UndoAsync(Undo(Document(policy), created.RevisionId, DeletedDocumentUndo.Refuse), default);

        result.Outcome.Should().Be(ConfigurationUndoOutcome.Undone);
        result.Revision!.Change.Should().Be("deleted");
        result.Revision.DocumentRevision.Should().BeNull();
        (await store.GetPolicyAsync(policy.PolicyId)).Should().BeNull();
    }

    [IntegrationTest]
    public async Task UndoAsync_OfDelete_RecreatesOnlyWhenAllowed()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(5));
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(10, current.PolicyId));
        await store.DeletePolicyAsync(policy.PolicyId);
        var documents = harness.CreateConfigurationDocuments();
        var deleted = (await documents.ListRevisionsAsync(Document(policy), default))[0];

        (await documents.UndoAsync(Undo(Document(policy), deleted.RevisionId, DeletedDocumentUndo.Refuse), default))
            .Outcome.Should().Be(ConfigurationUndoOutcome.RecreateRefused);
        (await store.GetPolicyAsync(policy.PolicyId)).Should().BeNull();

        var result = await documents.UndoAsync(Undo(Document(policy), deleted.RevisionId, DeletedDocumentUndo.Recreate), default);

        result.Outcome.Should().Be(ConfigurationUndoOutcome.Undone);
        result.Revision!.Change.Should().Be("created");
        result.Revision.DocumentRevision.Should().Be(3, "a re-created document must not reuse a revision a stale writer may hold");
        (await store.GetPolicyAsync(policy.PolicyId))!.RequestsPerWindow.Should().Be(10);
    }

    [IntegrationTest]
    public async Task UndoAsync_ConcurrentUndosOfTheSameChange_ApplyExactlyOnce()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(10));
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId));
        var bad = (await harness.CreateConfigurationDocuments().ListRevisionsAsync(Document(policy), default))[0];

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => harness.CreateConfigurationDocuments()
            .UndoAsync(Undo(Document(policy), bad.RevisionId, DeletedDocumentUndo.Recreate), default)));

        results.Count(result => result.Outcome == ConfigurationUndoOutcome.Undone).Should().Be(1);
        results.Count(result => result.Outcome == ConfigurationUndoOutcome.Superseded).Should().Be(3);
        (await store.GetPolicyAsync(policy.PolicyId))!.RequestsPerWindow.Should().Be(10);
    }

    [IntegrationTest]
    public async Task UndoAsync_OfAnUndo_ReappliesTheUndoneChange()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(10));
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId));
        var documents = harness.CreateConfigurationDocuments();
        var bad = (await documents.ListRevisionsAsync(Document(policy), default))[0];
        var undo = (await documents.UndoAsync(Undo(Document(policy), bad.RevisionId, DeletedDocumentUndo.Recreate), default)).Revision!;

        var redo = await documents.UndoAsync(Undo(Document(policy), undo.RevisionId, DeletedDocumentUndo.Recreate), default);

        redo.Outcome.Should().Be(ConfigurationUndoOutcome.Undone);
        redo.Revision!.RestoredFrom.Should().Be(undo.RevisionId);
        (await store.GetPolicyAsync(policy.PolicyId))!.RequestsPerWindow.Should().Be(20);
    }

    [IntegrationTest]
    public async Task UndoAsync_DocumentWrittenBeforeHistory_HasNothingToUndo()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(10));
        await harness.ExecuteAsync($"DELETE FROM {harness.Table("configuration_document_revisions")}");

        await harness.ReplayRevisionMigrationAsync();
        await harness.ReplayRevisionMigrationAsync();

        var documents = harness.CreateConfigurationDocuments();
        var baseline = (await documents.ListRevisionsAsync(Document(policy), default)).Should().ContainSingle().Subject;
        baseline.Change.Should().Be("baseline");
        (await documents.UndoAsync(Undo(Document(policy), baseline.RevisionId, DeletedDocumentUndo.Recreate), default))
            .Outcome.Should().Be(ConfigurationUndoOutcome.NothingToUndo);
        (await store.GetPolicyAsync(policy.PolicyId))!.RequestsPerWindow.Should().Be(10);
    }

    [IntegrationTest]
    public async Task Revisions_ManyChanges_KeepTheNewestThirtyTwoPerDocument()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var policy = await store.CreatePolicyAsync(Policy(1));
        var other = await store.CreatePolicyAsync(Policy(1));
        for (var limit = 2; limit <= 40; limit++)
        {
            var next = limit;
            await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(next, current.PolicyId));
        }

        var revisions = await harness.CreateConfigurationDocuments().ListRevisionsAsync(Document(policy), default);

        revisions.Should().HaveCount(PostgresConfigurationDocuments.RevisionsKept);
        revisions.Should().BeInDescendingOrder(revision => revision.RevisionId);
        revisions[0].DocumentRevision.Should().Be(40);
        (await harness.ScalarAsync<long>(
            $"SELECT count(*) FROM {harness.Table("configuration_document_revisions")} WHERE key = '{Key(other)}'")).Should().Be(1);
    }

    [IntegrationTest]
    public async Task UndoAsync_OidcProviderDisabled_RestoresProviderWithItsSecret()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateOidcStore();
        var provider = await store.CreateProviderAsync(EnabledProvider());
        await store.UpdateProviderAsync(provider.ProviderId, _ => DisabledProvider(provider.ProviderId));
        var documents = harness.CreateConfigurationDocuments();
        var key = new ConfigurationDocumentKey(PostgresOidcProviderStore.DocumentKind, provider.ProviderId.ToString("D"));
        var disabled = (await documents.ListRevisionsAsync(key, default))[0];

        var result = await documents.UndoAsync(Undo(key, disabled.RevisionId, DeletedDocumentUndo.Refuse), default);

        result.Outcome.Should().Be(ConfigurationUndoOutcome.Undone);
        var restored = await harness.CreateOidcStore().GetProviderAsync(provider.ProviderId);
        restored!.Enabled.Should().BeTrue();
        restored.ClientSecret.Should().Be("private-client-secret");
    }

    [IntegrationTest]
    public async Task MutateAsync_DeleteAndRecreateBetweenReadAndWrite_ReReadsRecreatedDocument()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = harness.CreateRateStore();
        var taskB = harness.CreateRateStore();
        var policy = await taskA.CreatePolicyAsync(Policy(10));
        var documents = harness.CreateConfigurationDocuments();
        using var firstReadObserved = new ManualResetEventSlim(false);
        using var recreated = new ManualResetEventSlim(false);
        var attempts = 0;

        var staleUpdate = Task.Run(() => taskA.UpdatePolicyAsync(policy.PolicyId, current =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                firstReadObserved.Set();
                recreated.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            }

            return Policy(current.RequestsPerWindow, current.PolicyId, current.Name + " (patched)");
        }));

        firstReadObserved.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        ConfigurationDocument<RateLimitPolicy>? afterRecreate;
        try
        {
            (await taskB.DeletePolicyAsync(policy.PolicyId)).Should().BeTrue();
            await taskB.CreatePolicyAsync(Policy(50, policy.PolicyId, "Recreated"));
            afterRecreate = await documents.FindAsync(RateCollection(), Key(policy), default);
        }
        finally { recreated.Set(); }

        var updated = await staleUpdate;
        afterRecreate!.Revision.Should().Be(2, "recreating a deleted key must never reuse an earlier revision");
        attempts.Should().Be(2, "the stale write must conflict against the recreated document and re-read it");
        updated!.RequestsPerWindow.Should().Be(50, "the stale read must not overwrite the recreated document");
        updated.Name.Should().Be("Recreated (patched)");
        (await documents.FindAsync(RateCollection(), Key(policy), default))!.Revision.Should().Be(3);
    }

    [IntegrationTest]
    public async Task WriteAsync_AfterDeleteAndRecreate_RejectsStaleRevision()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var collection = RateCollection();
        var policy = Policy(10);
        var key = Key(policy);

        (await documents.WriteAsync(collection, new(key, 0, policy), default)).Should().BeTrue();
        var first = (await documents.FindAsync(collection, key, default))!;
        first.Revision.Should().Be(1);
        (await documents.WriteAsync(collection, new(key, 0, Policy(99, policy.PolicyId)), default)).Should().BeFalse();

        (await documents.WriteAsync(collection, new(key, first.Revision, null), default)).Should().BeTrue();
        (await documents.WriteAsync(collection, new(key, 0, Policy(25, policy.PolicyId, "Recreated")), default)).Should().BeTrue();
        (await documents.FindAsync(collection, key, default))!.Revision.Should().Be(2);

        (await documents.WriteAsync(collection, new(key, first.Revision, Policy(11, policy.PolicyId)), default))
            .Should().BeFalse("a stale update holding revision 1 must not hit the recreated document");
        (await documents.WriteAsync(collection, new(key, first.Revision, null), default))
            .Should().BeFalse("a stale delete holding revision 1 must not remove the recreated document");

        var persisted = (await documents.FindAsync(collection, key, default))!;
        persisted.Value.RequestsPerWindow.Should().Be(25);
        persisted.Value.Name.Should().Be("Recreated");
    }

    [IntegrationTest]
    public async Task RevisionWatermarkMigration_BackfillsDeletedHistoryAndIsIdempotentOnReplay()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        var documents = harness.CreateConfigurationDocuments();
        var policy = await store.CreatePolicyAsync(Policy(10));
        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId));
        (await store.DeletePolicyAsync(policy.PolicyId)).Should().BeTrue();

        // Simulate a key deleted before the watermark migration was first applied.
        await harness.ExecuteAsync($"DELETE FROM {harness.Table("configuration_document_revision_watermarks")}");
        await harness.ReplayRevisionWatermarkMigrationAsync();
        await harness.ReplayRevisionWatermarkMigrationAsync();

        await store.CreatePolicyAsync(Policy(30, policy.PolicyId));
        (await documents.FindAsync(RateCollection(), Key(policy), default))!.Revision
            .Should().Be(3, "backfill from revision history must prevent reusing revisions of already-deleted keys");
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task FindAsync_CrossKeyCiphertextSwap_ThrowsCryptographicException()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var store = new PostgresRateLimitPolicyStore(documents);
        var source = await store.CreatePolicyAsync(Policy(10, name: "Source"));
        var target = await store.CreatePolicyAsync(Policy(99, name: "Target"));

        var sourcePayload = (await harness.ScalarAsync<byte[]>(
            $"SELECT payload FROM {harness.Table("configuration_documents")} WHERE kind = @kind AND key = @key",
            new NpgsqlParameter("kind", RateKind),
            new NpgsqlParameter("key", Key(source))))!;

        await harness.ExecuteAsync(
            $"UPDATE {harness.Table("configuration_documents")} SET payload = @payload WHERE kind = @kind AND key = @key",
            new NpgsqlParameter("payload", NpgsqlDbType.Bytea) { Value = sourcePayload },
            new NpgsqlParameter("kind", RateKind),
            new NpgsqlParameter("key", Key(target)));

        await Assert.ThrowsAsync<CryptographicException>(() =>
            documents.FindAsync(RateCollection(), Key(target), default));
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task FindAsync_RevisionReplay_ThrowsCryptographicException()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var store = new PostgresRateLimitPolicyStore(documents);
        var policy = await store.CreatePolicyAsync(Policy(10, name: "Rev1"));

        var rev1Payload = (await harness.ScalarAsync<byte[]>(
            $"SELECT payload FROM {harness.Table("configuration_documents")} WHERE kind = @kind AND key = @key",
            new NpgsqlParameter("kind", RateKind),
            new NpgsqlParameter("key", Key(policy))))!;

        await store.UpdatePolicyAsync(policy.PolicyId, current => Policy(20, current.PolicyId, "Rev2"));

        await harness.ExecuteAsync(
            $"UPDATE {harness.Table("configuration_documents")} SET payload = @payload WHERE kind = @kind AND key = @key",
            new NpgsqlParameter("payload", NpgsqlDbType.Bytea) { Value = rev1Payload },
            new NpgsqlParameter("kind", RateKind),
            new NpgsqlParameter("key", Key(policy)));

        await Assert.ThrowsAsync<CryptographicException>(() =>
            documents.FindAsync(RateCollection(), Key(policy), default));
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task FindAsync_AndUndo_LegacyPerKindCiphertext_ReadsAndReencryptsWithBoundPurpose()
    {
        await using var harness = await CreateHarnessAsync();
        var keyRing = new EphemeralDataProtectionProvider();
        var documents = harness.CreateConfigurationDocuments(keyRing);
        var store = new PostgresRateLimitPolicyStore(documents);
        var original = await store.CreatePolicyAsync(Policy(10, name: "Legacy"));
        var target = await store.CreatePolicyAsync(Policy(99, name: "Other"));
        await store.UpdatePolicyAsync(original.PolicyId, current => Policy(20, current.PolicyId, "Updated"));

        var legacyProtector = keyRing.CreateProtector("Honua.ConfigurationDocuments", RateKind);
        var legacyPayload = legacyProtector.Protect(
            JsonSerializer.SerializeToUtf8Bytes(original, SharedConfigurationJsonContext.Default.RateLimitPolicy));

        var revisions = await documents.ListRevisionsAsync(Document(original), default);
        var firstRevisionId = revisions[^1].RevisionId;
        await harness.ExecuteAsync(
            $"UPDATE {harness.Table("configuration_document_revisions")} SET payload = @payload WHERE revision_id = @id",
            new NpgsqlParameter("payload", NpgsqlDbType.Bytea) { Value = legacyPayload },
            new NpgsqlParameter("id", firstRevisionId));

        var undo = await documents.UndoAsync(Undo(Document(original), revisions[0].RevisionId, DeletedDocumentUndo.Recreate), default);
        undo.Outcome.Should().Be(ConfigurationUndoOutcome.Undone);
        var restored = (await documents.FindAsync(RateCollection(), Key(original), default))!;
        restored.Value.RequestsPerWindow.Should().Be(10);

        var reencryptedPayload = (await harness.ScalarAsync<byte[]>(
            $"SELECT payload FROM {harness.Table("configuration_documents")} WHERE kind = @kind AND key = @key",
            new NpgsqlParameter("kind", RateKind),
            new NpgsqlParameter("key", Key(original))))!;
        await harness.ExecuteAsync(
            $"UPDATE {harness.Table("configuration_documents")} SET payload = @payload WHERE kind = @kind AND key = @key",
            new NpgsqlParameter("payload", NpgsqlDbType.Bytea) { Value = reencryptedPayload },
            new NpgsqlParameter("kind", RateKind),
            new NpgsqlParameter("key", Key(target)));

        await Assert.ThrowsAsync<CryptographicException>(() =>
            documents.FindAsync(RateCollection(), Key(target), default));
    }

    private static ConfigurationCollection<RateLimitPolicy> RateCollection()
        => new(RateKind, SharedConfigurationJsonContext.Default.RateLimitPolicy);

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(ConfigurationDocumentRevisionTests));

    private static string Key(RateLimitPolicy policy) => policy.PolicyId.ToString("D");

    private static ConfigurationDocumentKey Document(RateLimitPolicy policy) => new(RateKind, Key(policy));

    private static ConfigurationUndoRequest Undo(ConfigurationDocumentKey document, long expectedRevisionId, DeletedDocumentUndo deleted)
        => new(new(document, deleted), expectedRevisionId);

    private static RateLimitPolicy Policy(int limit, Guid? id = null, string name = "Tenant") => new()
    {
        PolicyId = id ?? Guid.NewGuid(),
        Name = name,
        Scope = RateLimitScopes.Tenant,
        Key = "tenant-a",
        RequestsPerWindow = limit,
        WindowDuration = TimeSpan.FromMinutes(1)
    };

    private static OidcProviderConfiguration EnabledProvider() => new()
    {
        ProviderId = Guid.NewGuid(),
        Name = "Example",
        ProviderType = "Generic",
        Authority = "https://identity.example.com",
        ClientId = "example",
        ClientSecret = "private-client-secret",
    };

    private static OidcProviderConfiguration DisabledProvider(Guid id) => new()
    {
        ProviderId = id,
        Name = "Example",
        ProviderType = "Generic",
        Authority = "https://identity.example.com",
        ClientId = "example",
        ClientSecret = "private-client-secret",
        Enabled = false
    };
}
