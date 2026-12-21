// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningAuditIntegrationTests
{
    [IntegrationTest]
    public async Task Reconcile_WhenLockLostMidOperation_DoesNotResetNewHoldersState()
    {
        var store = CreateFeatureStore();
        await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var (versionLock, lost) = CreateSimulatedLostLock();
        var manager = CreateVersionManager(versionLock);
        var version = await CreatePublicVersionAsync(manager);

        var openCount = 0;
        var provider = new InterceptingConnectionProvider(
            new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema),
            async () =>
            {
                // Call 1 = LoadVersionAsync, Call 2 = SetVersionStateAsync(Reconciling),
                // Call 3 = AdvancePrefixAsync (inside try -> finally!).
                if (Interlocked.Increment(ref openCount) == 3)
                {
                    await SetStateAsync(version.VersionId, VersionState.Posting);
                    await lost.CancelAsync();
                }
            });
        var racingManager = new PostgresVersionManager(provider, _schema, versionLock);

        var act = () => racingManager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        await act.Should().ThrowAsync<VersionLockedException>();

        var state = await ReadStateAsync(version.VersionId);
        state.Should().Be(VersionState.Posting, "an evicted lock holder must not overwrite the new holder's state");
    }

    [IntegrationTest]
    public async Task Reconcile_WhenLockLostWithoutSuccessor_RecoversVersionStateToActive()
    {
        var store = CreateFeatureStore();
        await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var (versionLock, lost) = CreateSimulatedLostLock();
        var manager = CreateVersionManager(versionLock);
        var version = await CreatePublicVersionAsync(manager);

        var openCount = 0;
        var provider = new InterceptingConnectionProvider(
            new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema),
            async () =>
            {
                if (Interlocked.Increment(ref openCount) == 3)
                {
                    await lost.CancelAsync();
                }
            });
        var racingManager = new PostgresVersionManager(provider, _schema, versionLock);

        var act = () => racingManager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        await act.Should().ThrowAsync<VersionLockedException>();

        var state = await ReadStateAsync(version.VersionId);
        state.Should().Be(VersionState.Active, "lease loss without a successor must recover the version state");
    }

    [IntegrationTest]
    public async Task Reconcile_Clean_LeavesVersionActiveAndDeletable()
    {
        var manager = CreateVersionManager();
        var version = await CreatePublicVersionAsync(manager);

        var result = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);

        result.CanPost.Should().BeTrue();
        (await ReadStateAsync(version.VersionId)).Should().Be(VersionState.Active);
        (await manager.DeleteAsync(version.VersionId, CancellationToken.None)).Should().BeTrue();
    }

    [IntegrationTest]
    public async Task Post_Succeeds_LeavesVersionActiveAndDeletable()
    {
        var manager = CreateVersionManager();
        var version = await CreatePublicVersionAsync(manager);
        await CreateFeatureStore().ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(creates: [BuildFeature("Branch", (1, 1))], versionContext: VersionContext.ForVersion(version)),
            CancellationToken.None);

        var result = await manager.PostAsync(version.VersionId, CancellationToken.None);

        result.Posted.Should().BeTrue();
        (await ReadStateAsync(version.VersionId)).Should().Be(VersionState.Active);
        (await manager.DeleteAsync(version.VersionId, CancellationToken.None)).Should().BeTrue();
    }

    [IntegrationTest]
    public async Task Reconcile_WhenVersionAlteredMidOperation_LeavesVersionActive()
    {
        var manager = CreateVersionManager();
        var version = await CreatePublicVersionAsync(manager);
        var altered = false;
        var provider = new InterceptingConnectionProvider(
            new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema),
            async () =>
            {
                if (!altered && await ReadStateAsync(version.VersionId) == VersionState.Reconciling)
                {
                    altered = true;
                    await manager.AlterAsync(
                        new AlterVersionRequest(version.VersionId, Description: "altered"), CancellationToken.None);
                }
            });

        await new PostgresVersionManager(provider, _schema)
            .ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);

        altered.Should().BeTrue();
        (await ReadStateAsync(version.VersionId)).Should().Be(VersionState.Active);
    }

    [IntegrationTest]
    public async Task ResolveVisibleAsync_BareNameShadowedByOlderPrivateVersion_ReturnsVisiblePublicVersion()
    {
        var manager = CreateVersionManager();
        var branchName = $"shadow_{Guid.NewGuid():N}";
        await manager.CreateAsync(new CreateVersionRequest(branchName, "alice", VersionAccess.Private), CancellationToken.None);
        var publicVersion = await manager.CreateAsync(new CreateVersionRequest(branchName, "bob", VersionAccess.Public), CancellationToken.None);

        var resolved = await manager.ResolveVisibleAsync(
            new VersionIdentityLookup(branchName, "charlie", VersionVisibilityScope.CallerVisible),
            CancellationToken.None);

        resolved.Should().NotBeNull();
        resolved!.Value.VersionId.Should().Be(publicVersion.VersionId);
    }

    private async Task SetStateAsync(Guid versionId, VersionState state)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET state = @state WHERE version_id = @id", conn);
        cmd.Parameters.AddWithValue("state", (short)state);
        cmd.Parameters.AddWithValue("id", versionId);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<VersionState> ReadStateAsync(Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT state FROM honua.gdb_versions WHERE version_id = @id", conn);
        cmd.Parameters.AddWithValue("id", versionId);
        return (VersionState)(short)(await cmd.ExecuteScalarAsync())!;
    }
}
