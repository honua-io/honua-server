// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using DbUp;
using DbUp.Helpers;
using Honua.Db.Postgres.Features.Infrastructure;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Geoprocessing;

[Collection("Database")]
public sealed class PostgresWorkspaceStoreTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public Task Workspace_ExpiredActiveRowsReleaseQuotaWithoutCleanup()
        => WithStoresAsync(async stores =>
        {
            var original = await stores[0].GetOrCreateNamedAsync(Workspace("owner", "analysis"), 1);
            await stores[0].CreateAsync(Artifact(original.WorkspaceId, "output", "data:text/plain,old") with { SizeBytes = 3 });
            var overLimit = () => stores[1].GetOrCreateNamedAsync(Workspace("owner", "replacement"), 1);
            await overLimit.Should().ThrowAsync<WorkspaceQuotaExceededException>();

            // Leave the persisted state Active: no cleanup service or sweep runs.
            await stores[0].ExtendExpirationAsync(original.WorkspaceId, DateTimeOffset.UtcNow.AddMinutes(-1));
            (await stores[1].GetAsync(original.WorkspaceId))!.State.Should().Be(WorkspaceLifecycleState.Active);
            var expiredUsage = await stores[1].GetUsageSummaryAsync("owner");
            expiredUsage.ActiveWorkspaceCount.Should().Be(0);
            expiredUsage.TotalArtifactCount.Should().Be(0);
            expiredUsage.TotalStorageBytes.Should().Be(0);

            var replacement = await stores[2].GetOrCreateNamedAsync(Workspace("owner", "analysis"), 1);
            replacement.WorkspaceId.Should().NotBe(original.WorkspaceId);
            (await stores[3].GetUsageSummaryAsync("owner")).ActiveWorkspaceCount.Should().Be(1);
            (await stores[3].ListByOwnerAsync("owner")).Should().HaveCount(2);
        });

    [IntegrationTest]
    public Task Workspace_CountQuotaSerializesDifferentLabelsScopesAndCreationPaths()
        => WithStoresAsync(async stores =>
        {
            var attempts = await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
            {
                var proposal = Workspace("owner", "quota-" + i) with { ScopeId = i % 2 == 0 ? null : "optional" };
                try
                {
                    return i % 2 == 0
                        ? await stores[i % stores.Length].GetOrCreateNamedAsync(proposal, 3)
                        : await stores[i % stores.Length].CreateWithQuotaAsync(proposal, 3);
                }
                catch (WorkspaceQuotaExceededException)
                {
                    return null;
                }
            }));
            var created = attempts.OfType<Workspace>().ToArray();
            created.Should().HaveCount(3);
            (await stores[0].GetUsageSummaryAsync("owner")).ActiveWorkspaceCount.Should().Be(3);
            (await stores[1].GetOrCreateNamedAsync(created[0] with { WorkspaceId = "unused" }, 3))
                .WorkspaceId.Should().Be(created[0].WorkspaceId);
            await stores[2].GetOrCreateNamedAsync(Workspace("another-owner", "quota"), 3);
            await stores[2].TransitionStateAsync(created[0].WorkspaceId, WorkspaceLifecycleState.Expired);
            await stores[3].GetOrCreateNamedAsync(Workspace("owner", "replacement"), 3);
            (await stores[0].GetUsageSummaryAsync("owner")).ActiveWorkspaceCount.Should().Be(3);
        });

    [IntegrationTest]
    public Task NamedWorkspace_ConcurrentProvidersShareOneDurableIdentity()
        => WithStoresAsync(async stores =>
        {
            var proposal = Workspace("alice", "analysis");
            var workspaces = await Task.WhenAll(Enumerable.Range(0, 16).Select(i =>
                stores[i % stores.Length].GetOrCreateNamedAsync(proposal with { WorkspaceId = Guid.NewGuid().ToString("N") })));
            workspaces.Select(w => w.WorkspaceId).Distinct().Should().ContainSingle();
            var reread = await stores[3].GetAsync(workspaces[0].WorkspaceId);
            reread.Should().NotBeNull();
            reread!.OwnerId.Should().Be("alice");
            reread.Label.Should().Be("analysis");
            (await stores[3].ListByOwnerAsync("alice")).Should().ContainSingle();
        });

    [IntegrationTest]
    public Task NamedWorkspace_SeparatesOwnerOptionalScopeAndExpiredRecords()
        => WithStoresAsync(async stores =>
        {
            var template = Workspace("alice", "分析");
            var first = await stores[0].GetOrCreateNamedAsync(template);
            var otherOwner = await stores[0].GetOrCreateNamedAsync(template with { WorkspaceId = "other-owner", OwnerId = "bob" });
            var scoped = await stores[0].GetOrCreateNamedAsync(template with { WorkspaceId = "scoped", ScopeId = "existing-scope" });
            var unscoped = await stores[1].GetOrCreateNamedAsync(template with { WorkspaceId = "unused" });
            unscoped.WorkspaceId.Should().Be(first.WorkspaceId);
            new[] { first.WorkspaceId, otherOwner.WorkspaceId, scoped.WorkspaceId }.Should().OnlyHaveUniqueItems();
            await stores[0].ExtendExpirationAsync(first.WorkspaceId, DateTimeOffset.UtcNow.AddMinutes(-1));
            var replacement = await stores[2].GetOrCreateNamedAsync(template with { WorkspaceId = "fresh" });
            replacement.WorkspaceId.Should().Be("fresh");
            (await stores[0].ListExpiredAsync(DateTimeOffset.UtcNow, 1)).Should().ContainSingle().Which.WorkspaceId.Should().Be(first.WorkspaceId);
        });

    [IntegrationTest]
    public Task Artifact_ConcurrentNonOverwriteHasOneWinnerAndExactContent()
        => WithStoresAsync(async stores =>
        {
            var workspace = await stores[0].CreateAsync(Workspace("owner", "scratch"));
            var template = Artifact(workspace.WorkspaceId, "Résumé", "data:application/json,{\"count\":7}") with
            {
                SizeBytes = 42,
                Metadata = new Dictionary<string, string> { ["unicode"] = "日本語", ["empty"] = "" }
            };
            var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
                stores[i % stores.Length].AddOrReplaceAsync(template with { ArtifactId = Guid.NewGuid().ToString("N"), Label = i % 2 == 0 ? "Résumé" : "RÉSUMÉ" }, false)));
            var winner = results.Where(a => a is not null).Should().ContainSingle().Subject!;
            var reread = await ((IArtifactStore)stores[3]).GetAsync(winner.ArtifactId);
            reread.Should().BeEquivalentTo(winner);
            var usage = await stores[3].GetUsageSummaryAsync("owner");
            usage.ActiveWorkspaceCount.Should().Be(1);
            usage.TotalArtifactCount.Should().Be(1);
            usage.TotalStorageBytes.Should().Be(42);
            (await stores[3].GetAsync(workspace.WorkspaceId))!.Artifacts.Should().ContainSingle();
            (await stores[3].GetAsync(workspace.WorkspaceId))!.StorageBytes.Should().Be(42);
            (await stores[3].ListByOwnerAsync("owner")).Should().ContainSingle().Which.StorageBytes.Should().Be(42);
        });

    [IntegrationTest]
    public Task Artifact_OverwriteFailureRollsBackThenSuccessfulReplacementPersists()
        => WithStoresAsync(async stores =>
        {
            var workspace = await stores[0].CreateAsync(Workspace("owner", "scratch"));
            var original = Artifact(workspace.WorkspaceId, "output", "data:text/plain,original") with { SizeBytes = 8 };
            await stores[0].AddOrReplaceAsync(original, false);
            var other = Artifact(workspace.WorkspaceId, "different-output", "data:text/plain,other");
            await stores[0].CreateAsync(other);
            var fail = () => stores[1].AddOrReplaceAsync(original with { ArtifactId = other.ArtifactId, Uri = "data:text/plain,failed" }, true);
            await fail.Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == PostgresErrorCodes.UniqueViolation);
            (await ((IArtifactStore)stores[2]).GetAsync(original.ArtifactId)).Should().BeEquivalentTo(original);
            var replacement = original with { ArtifactId = "replacement", Uri = "data:text/plain,new", SizeBytes = 3 };
            await stores[2].AddOrReplaceAsync(replacement, true);
            (await ((IArtifactStore)stores[3]).GetAsync(original.ArtifactId)).Should().BeNull();
            (await ((IArtifactStore)stores[3]).GetAsync(replacement.ArtifactId)).Should().BeEquivalentTo(replacement);
            (await stores[3].GetUsageSummaryAsync("owner")).TotalStorageBytes.Should().Be(3);
        });

    [IntegrationTest]
    public Task Artifact_ExpiredWorkspaceRejectsWriteAndWorkspaceDeletionRequiresCleanup()
        => WithStoresAsync(async stores =>
        {
            var workspace = await stores[0].CreateAsync(Workspace("owner", "scratch"));
            var artifact = await stores[0].CreateAsync(Artifact(workspace.WorkspaceId, "output", "https://example.invalid/owned-by-another-provider"));
            (await stores[1].DeleteAsync(workspace.WorkspaceId)).Should().BeFalse();
            await stores[0].ExtendExpirationAsync(workspace.WorkspaceId, DateTimeOffset.UtcNow.AddSeconds(-1));
            var write = () => stores[1].AddOrReplaceAsync(artifact with { ArtifactId = "replacement" }, true);
            await write.Should().ThrowAsync<InvalidOperationException>();
            (await ((IArtifactStore)stores[2]).GetAsync(artifact.ArtifactId)).Should().BeEquivalentTo(artifact);
            (await ((IArtifactStore)stores[2]).DeleteAsync(artifact.ArtifactId)).Should().BeTrue();
            (await stores[2].DeleteAsync(workspace.WorkspaceId)).Should().BeTrue();
            (await stores[3].GetAsync(workspace.WorkspaceId)).Should().BeNull();
        });

    [IntegrationTest]
    public Task Artifact_NegativeSizeAndCancelledWritePreserveExistingOutput()
        => WithStoresAsync(async stores =>
        {
            var workspace = await stores[0].CreateAsync(Workspace("owner", "scratch"));
            var original = await stores[0].CreateAsync(Artifact(workspace.WorkspaceId, "output", "data:text/plain,original"));
            var invalid = () => stores[1].AddOrReplaceAsync(original with { SizeBytes = -1 }, true);
            await invalid.Should().ThrowAsync<ArgumentOutOfRangeException>();
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var cancelled = () => stores[1].AddOrReplaceAsync(original with { ArtifactId = "cancelled" }, true, cancellation.Token);
            await cancelled.Should().ThrowAsync<OperationCanceledException>();
            (await ((IArtifactStore)stores[2]).GetAsync(original.ArtifactId)).Should().BeEquivalentTo(original);
        });

    [IntegrationTest]
    public Task Artifact_ConcurrentOwnerWritesEnforceCountAndBytesAcrossWorkspaces()
        => WithStoresAsync(async stores =>
        {
            var first = await stores[0].CreateAsync(Workspace("owner", "first"));
            var second = await stores[1].CreateAsync(Workspace("owner", "second"));
            foreach (var quota in new[]
            {
                new WorkspaceQuota { MaxArtifactCount = 3 },
                new WorkspaceQuota { MaxStorageBytes = 9 }
            })
            {
                var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
                {
                    try
                    {
                        return await stores[i % 4].CreateArtifactWithQuotaAsync(
                            Artifact(i % 2 == 0 ? first.WorkspaceId : second.WorkspaceId, "out-" + i, "data:,abc") with { SizeBytes = 3 }, quota);
                    }
                    catch (WorkspaceQuotaExceededException)
                    {
                        return null;
                    }
                }));
                attempts.OfType<Artifact>().Should().HaveCount(3);
                var usage = await stores[2].GetUsageSummaryAsync("owner");
                usage.TotalArtifactCount.Should().Be(3);
                usage.TotalStorageBytes.Should().Be(9);
                foreach (var artifact in attempts.OfType<Artifact>())
                {
                    await ((IArtifactStore)stores[3]).DeleteAsync(artifact.ArtifactId);
                }
            }
        });

    [IntegrationTest]
    public Task Artifact_PublicationRetryAndQuotaDenialPreserveOwnedOutput()
        => WithStoresAsync(async stores =>
        {
            var workspace = await stores[0].CreateAsync(Workspace("owner", "scratch"));
            var output = Artifact(workspace.WorkspaceId, "result", "data:,abc") with { SizeBytes = 3 };
            var quota = new WorkspaceQuota { MaxArtifactCount = 1, MaxStorageBytes = 3 };
            var accepted = 0;
            Task<bool> Accept(CancellationToken _) { accepted++; return Task.FromResult(true); }
            await stores[0].PublishAsync(output, false, quota, Accept);
            await stores[1].PublishAsync(output, false, quota, Accept);
            accepted.Should().Be(2);
            (await stores[2].ListByWorkspaceAsync(workspace.WorkspaceId)).Should().ContainSingle().Which.Should().BeEquivalentTo(output);
            var collision = () => stores[2].PublishAsync(output with { ArtifactId = "another-operation" }, false, quota, Accept);
            await collision.Should().ThrowAsync<ArtifactAlreadyExistsException>();
            var tooLarge = () => stores[2].PublishAsync(output with { SizeBytes = 4 }, true, quota, Accept);
            await tooLarge.Should().ThrowAsync<WorkspaceQuotaExceededException>();
            accepted.Should().Be(2, "collision and quota validation precede durable publication");
            var denied = await stores[2].PublishAsync(output with { Uri = "data:,stale" }, true, quota, _ => Task.FromResult(false));
            denied.Should().BeNull();
            (await ((IArtifactStore)stores[3]).GetAsync(output.ArtifactId)).Should().BeEquivalentTo(output);
            var replacement = output with { ArtifactId = "new-operation", Uri = "data:,new" };
            await stores[3].PublishAsync(replacement, true, quota, Accept);
            (await stores[0].GetUsageSummaryAsync("owner")).TotalStorageBytes.Should().Be(3);
            (await ((IArtifactStore)stores[0]).GetAsync(output.ArtifactId)).Should().BeNull();
        });

    [IntegrationTest]
    public Task Artifact_PublicationGateSerializesFenceAndStorageAcrossAttempts()
        => WithStoresAsync(async (stores, pids) =>
        {
            var workspace = await stores[0].CreateAsync(Workspace("owner", "scratch"));
            var old = Artifact(workspace.WorkspaceId, "result", "data:,old");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldWrite = stores[0].PublishAsync(old, true, WorkspaceQuota.Default, async ct =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
                return true;
            });
            Task<Artifact?> newWrite;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var blockerPid = Volatile.Read(ref pids[0]);
                Volatile.Write(ref pids[1], 0);
                var newer = old with { ArtifactId = "new-attempt", Uri = "data:,new" };
                newWrite = stores[1].PublishAsync(newer, true, WorkspaceQuota.Default, _ => Task.FromResult(true));
                var blocked = await WaitUntilBlockedAsync(blockerPid, () => Volatile.Read(ref pids[1]), newWrite);
                blocked.Should().BeTrue("the second publish attempt must block on the first writer's database lock");
                newWrite.IsCompleted.Should().BeFalse("the second publish attempt must not complete before the first writer releases the gate");
            }
            finally
            {
                release.TrySetResult();
            }

            await Task.WhenAll(oldWrite, newWrite);
            var expectedNewer = old with { ArtifactId = "new-attempt", Uri = "data:,new" };
            (await stores[2].ListByWorkspaceAsync(workspace.WorkspaceId)).Should().ContainSingle().Which.Should().BeEquivalentTo(expectedNewer);
            (await stores[3].PublishAsync(old, true, WorkspaceQuota.Default, _ => Task.FromResult(false))).Should().BeNull();
            (await stores[2].ListByWorkspaceAsync(workspace.WorkspaceId)).Should().ContainSingle().Which.Should().BeEquivalentTo(expectedNewer);
            var empty = await stores[0].CreateAsync(Workspace("owner", "empty"));
            await stores[0].PublishAsync(old with { WorkspaceId = empty.WorkspaceId }, false, WorkspaceQuota.Default, _ => Task.FromResult(false));
            (await stores[1].ListByWorkspaceAsync(empty.WorkspaceId)).Should().BeEmpty();
        });

    [IntegrationTest]
    public Task ManagedStreamRetention_UsesPublishedObjectIdentityUntilCanonicalArtifactDeletion()
        => WithStoresAsync(async stores =>
        {
            var workspace = await stores[0].CreateAsync(Workspace("alice", "streams"));
            var artifact = await stores[0].CreateAsync(Artifact(workspace.WorkspaceId, "stream", "opaque-stream") with
            {
                Metadata = new Dictionary<string, string>
                {
                    [WorkspaceStreamProvenance.Published] = "v1",
                    [WorkspaceStreamProvenance.ObjectKey] = "gp/producer/a1/features/output.ndjson",
                    [WorkspaceStreamProvenance.StoreReference] = "shared-volume",
                }
            });
            (await stores[1].HasRetainedStreamAsync("gp/producer/a1/features/output.ndjson", "shared-volume")).Should().BeTrue();
            (await stores[1].HasRetainedStreamAsync("gp/producer/a1/features/other.ndjson", "shared-volume")).Should().BeFalse();
            (await stores[1].HasRetainedStreamAsync("gp/producer/a1/features/output.ndjson", "other-store")).Should().BeFalse();
            await stores[0].TransitionStateAsync(artifact.ArtifactId, ArtifactLifecycleState.Promoted);
            // Promotion and source cleanup cannot introduce a gap while a referenced row remains.
            (await stores[2].HasRetainedStreamAsync("gp/producer/a1/features/output.ndjson", "shared-volume")).Should().BeTrue();
            await ((IArtifactStore)stores[0]).DeleteAsync(artifact.ArtifactId);
            (await stores[3].HasRetainedStreamAsync("gp/producer/a1/features/output.ndjson", "shared-volume")).Should().BeFalse();
        });

    private Task WithStoresAsync(Func<PostgresWorkspaceStore[], Task> action)
        => WithStoresAsync((stores, _) => action(stores));

    private async Task WithStoresAsync(Func<PostgresWorkspaceStore[], int[], Task> action)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresWorkspaceStoreTests));
        try
        {
            var migration = await File.ReadAllTextAsync(Path.Join(AppContext.BaseDirectory, "Migrations", "119_CreateGeoprocessingWorkspaces.sql"));
            var streamIndex = await File.ReadAllTextAsync(Path.Join(AppContext.BaseDirectory, "Migrations", "132_IndexManagedWorkspaceStreamRetention.sql"));
            var upgrader = DeployChanges.To.PostgresqlDatabase(fixture.ConnectionString)
                .JournalTo(new NullJournal())
                .WithScript("119_CreateGeoprocessingWorkspaces.sql", migration)
                .WithScript("132_IndexManagedWorkspaceStreamRetention.sql", streamIndex)
                .WithVariable("HonuaSchema", SchemaSearchPath.ValidateAndQuote(schema))
                .WithTransaction().Build();
            upgrader.PerformUpgrade().Successful.Should().BeTrue();
            upgrader.PerformUpgrade().Successful.Should().BeTrue(); // Actual DbUp substitution and idempotence.
            var pids = new int[4];
            var stores = Enumerable.Range(0, 4).Select(index =>
            {
                var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
                provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
                {
                    var connection = await fixture.DataSource.OpenConnectionAsync(call.Arg<CancellationToken>());
                    Volatile.Write(ref pids[index], connection.ProcessID);
                    return (DbConnection)connection;
                });
                return new PostgresWorkspaceStore(provider, schema);
            }).ToArray();
            await action(stores, pids);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task<bool> WaitUntilBlockedAsync(int blockerPid, Func<int> readWaiterPid, Task waiterTask)
    {
        await using var observer = await fixture.DataSource.OpenConnectionAsync();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !waiterTask.IsCompleted)
        {
            var waiterPid = readWaiterPid();
            if (waiterPid > 0 && await IsBlockedByAsync(observer, blockerPid, waiterPid))
            {
                return true;
            }

            await Task.Delay(25);
        }

        return false;
    }

    private static async Task<bool> IsBlockedByAsync(NpgsqlConnection observer, int blockerPid, int waiterPid)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = @waiter AND @blocker = ANY(pg_blocking_pids(pid)))",
            observer);
        command.Parameters.AddWithValue("waiter", waiterPid);
        command.Parameters.AddWithValue("blocker", blockerPid);
        return await command.ExecuteScalarAsync() is true;
    }

    private static Workspace Workspace(string owner, string label) => new()
    {
        WorkspaceId = Guid.NewGuid().ToString("N"),
        Kind = WorkspaceKind.Scratch,
        OwnerId = owner,
        Label = label,
        State = WorkspaceLifecycleState.Active,
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        ExpiresAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds())
    };

    private static Artifact Artifact(string workspace, string label, string uri) => new()
    {
        ArtifactId = Guid.NewGuid().ToString("N"),
        WorkspaceId = workspace,
        Kind = ArtifactKind.File,
        Label = label,
        State = ArtifactLifecycleState.Available,
        Uri = uri,
        ContentType = "text/plain",
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    };
}
