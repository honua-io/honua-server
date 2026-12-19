// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningMissingOpsTests
{
    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task SessionsAndPurgeLock_EnforceSingleWriterMultipleReadersAndRecovery()
    {
        var manager = CreateVersionManager();
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"Sessions{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);

        var edit = await StartInitialSessionsAsync(manager, version.VersionId);
        await AssertEditSessionContentionAndRenewalAsync(manager, version.VersionId, edit);
        await AssertPurgeLockRecoveryAsync(manager, version.VersionId, edit.SessionId);
    }

    private static async Task<VersionSessionInfo> StartInitialSessionsAsync(
        PostgresVersionManager manager,
        Guid versionId)
    {
        var edit = await manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = versionId,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
            LeaseDuration = TimeSpan.FromMinutes(10),
        });
        var reader1 = await manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = versionId,
            Mode = VersionSessionMode.Read,
            Owner = "bob",
        });
        var reader2 = await manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = versionId,
            Mode = VersionSessionMode.Read,
            Owner = "carol",
        });

        reader1.SessionId.Should().NotBe(reader2.SessionId);
        (await manager.GetActiveSessionsAsync(versionId)).Should().HaveCount(3);
        return edit;
    }

    private static async Task AssertEditSessionContentionAndRenewalAsync(
        PostgresVersionManager manager,
        Guid versionId,
        VersionSessionInfo edit)
    {
        await FluentActions.Awaiting(() => manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = versionId,
            Mode = VersionSessionMode.Edit,
            Owner = "bob",
        })).Should().ThrowAsync<VersionLockedException>();

        await FluentActions.Awaiting(() => manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = versionId,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
            SessionId = Guid.NewGuid(),
        })).Should().ThrowAsync<VersionLockedException>();

        var renewed = await manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = versionId,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
            SessionId = edit.SessionId,
            LeaseDuration = TimeSpan.FromMinutes(20),
        });
        renewed.SessionId.Should().Be(edit.SessionId);
        renewed.ExpiresAt.Should().BeAfter(edit.ExpiresAt);
    }

    private static async Task AssertPurgeLockRecoveryAsync(
        PostgresVersionManager manager,
        Guid versionId,
        Guid editSessionId)
    {
        await FluentActions.Awaiting(() => manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = versionId,
            Rows = [new VersionRowTarget(PointsLayerId, 1)],
            CallerOwner = "bob",
        })).Should().ThrowAsync<VersionLockedException>();

        (await manager.StopSessionAsync(new VersionStopSessionRequest
        {
            VersionId = versionId,
            Mode = VersionSessionMode.Edit,
            Owner = "bob",
            SessionId = editSessionId,
        })).Should().BeFalse();

        var purgedBob = await manager.PurgeLockAsync(new VersionPurgeLockRequest(versionId, "admin", "bob"));
        purgedBob.PurgedSessionCount.Should().Be(1);
        purgedBob.LockReleased.Should().BeTrue();

        var purgedAll = await manager.PurgeLockAsync(new VersionPurgeLockRequest(versionId, "admin"));
        purgedAll.PurgedSessionCount.Should().Be(2);
        purgedAll.LockReleased.Should().BeTrue();
        (await manager.GetActiveSessionsAsync(versionId)).Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task StartSessionAsync_ExpiredEditSessionPruned_AndBusyVersionRejected()
    {
        var manager = CreateVersionManager();
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"Expiry{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);

        var first = await manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = version.VersionId,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
            LeaseDuration = TimeSpan.FromSeconds(30),
        });
        await ExpireSessionAsync(first.SessionId);

        var takeover = await manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = version.VersionId,
            Mode = VersionSessionMode.Edit,
            Owner = "bob",
        });
        takeover.Owner.Should().Be("bob");
        (await manager.StopSessionAsync(new VersionStopSessionRequest
        {
            VersionId = version.VersionId,
            Mode = VersionSessionMode.Edit,
            Owner = "bob",
            SessionId = takeover.SessionId,
        })).Should().BeTrue();

        await MarkVersionPostingAsync(version.VersionId);
        await FluentActions.Awaiting(() => manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = version.VersionId,
            Mode = VersionSessionMode.Edit,
            Owner = "carol",
        })).Should().ThrowAsync<VersionLockedException>();
    }

    private async Task ExpireSessionAsync(Guid sessionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var expire = new NpgsqlCommand(
            "UPDATE honua.version_sessions SET expires_at = now() - interval '1 second' WHERE session_id = @sid", conn);
        expire.Parameters.AddWithValue("sid", sessionId);
        await expire.ExecuteNonQueryAsync();
    }

    private async Task MarkVersionPostingAsync(Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var markPosting = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET state = 2 WHERE version_id = @id", conn);
        markPosting.Parameters.AddWithValue("id", versionId);
        await markPosting.ExecuteNonQueryAsync();
    }
}
