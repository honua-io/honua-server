// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;
using static Honua.Tests.Shared.StagedUploadAssertions;

namespace Honua.Db.Postgres.Tests.Features.StagedUploads;

[Collection("Database")]
public sealed class StagedArtifactLeaseStoreTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan _duration = TimeSpan.FromMinutes(5);
    private StagedUploadSchema _schema = null!;

    public async Task InitializeAsync() => _schema = await StagedUploadSchema.CreateAsync(fixture);

    public async Task DisposeAsync() => await _schema.DisposeAsync();

    [IntegrationTest]
    public async Task Claim_UnfinishedForeignOrExpiredArtifact_IsRefused()
    {
        var leases = _schema.NewLeaseStore();
        var unfinished = new StagedArtifactHold(await BeginAsync("unfinished"), "job");
        var published = new StagedArtifactHold(await PublishAsync("published"), "job");

        await ShouldFailAsync(() => leases.ClaimAsync(unfinished, _duration), StagedUploadFailure.InvalidState);
        await ShouldFailAsync(
            () => leases.ClaimAsync(published with { Session = published.Session with { OwnerId = "intruder" } }, _duration),
            StagedUploadFailure.NotFound);
        await _schema.ExpireSessionAsync(published.Session.SessionId);
        await ShouldFailAsync(() => leases.ClaimAsync(published, _duration), StagedUploadFailure.Expired);
    }

    [IntegrationTest]
    public async Task Claim_AfterExpiry_IsKeptByTheLiveHolderAndRefusedToOthers()
    {
        var hold = new StagedArtifactHold(await PublishAsync("resumed"), "job");
        var leases = _schema.NewLeaseStore();
        await leases.ClaimAsync(hold, _duration);
        await _schema.ExpireSessionAsync(hold.Session.SessionId);

        (await leases.ClaimAsync(hold, _duration)).ContentKey.Should().Be("content.1");
        await ShouldFailAsync(() => leases.ClaimAsync(hold with { HolderId = "late-job" }, _duration), StagedUploadFailure.Expired);

        await _schema.ExpireLeasesAsync();
        await ShouldFailAsync(() => leases.ClaimAsync(hold, _duration), StagedUploadFailure.Expired);
    }

    [IntegrationTest]
    public async Task Claim_SeveralHoldersAndRetries_KeepIndependentLeases()
    {
        var session = await PublishAsync("shared");
        var first = new StagedArtifactHold(session, "job-1");
        var second = new StagedArtifactHold(session, "job-2");
        var leases = _schema.NewLeaseStore();
        await leases.ClaimAsync(first, _duration);
        await leases.ClaimAsync(first, _duration);
        await leases.ClaimAsync(second, _duration);

        await leases.ReleaseAsync(first);
        await leases.ReleaseAsync(first);

        await ShouldFailAsync(() => leases.RenewAsync(first, _duration), StagedUploadFailure.LeaseNotHeld);
        await ShouldFailAsync(() => leases.GetHeldAsync(first), StagedUploadFailure.LeaseNotHeld);
        (await leases.GetHeldAsync(second)).ContentKey.Should().Be("content.1");
    }

    [IntegrationTest]
    public async Task Release_ByAnotherOwner_KeepsTheLease()
    {
        var hold = new StagedArtifactHold(await PublishAsync("held"), "job");
        var leases = _schema.NewLeaseStore();
        await leases.ClaimAsync(hold, _duration);

        await leases.ReleaseAsync(hold with { Session = hold.Session with { OwnerId = "intruder" } });

        await leases.RenewAsync(hold, _duration);
        (await leases.GetHeldAsync(hold)).ContentKey.Should().Be("content.1");
    }

    [IntegrationTest]
    public async Task ExpireDue_LeasedArtifact_IsKeptUntilTheLeaseEnds()
    {
        var hold = new StagedArtifactHold(await PublishAsync("leased"), "job");
        var leases = _schema.NewLeaseStore();
        await leases.ClaimAsync(hold, _duration);
        await _schema.ExpireSessionAsync(hold.Session.SessionId);

        await _schema.NewCleanupStore().ExpireDueAsync(StagedUploadSchema.Tombstone);
        await leases.RenewAsync(hold, _duration);
        (await StoredStateAsync(hold)).Should().Be("completed");

        await _schema.ExpireLeasesAsync();
        await ShouldFailAsync(() => leases.RenewAsync(hold, _duration), StagedUploadFailure.LeaseNotHeld);
        await _schema.NewCleanupStore().ExpireDueAsync(StagedUploadSchema.Tombstone);
        (await StoredStateAsync(hold)).Should().Be("expired");
    }

    [IntegrationTest]
    public async Task RenewRacingTheSweep_NeverLosesAnArtifactItRenewed()
    {
        var renewedCount = 0;
        for (var round = 0; round < 20; round++)
        {
            var hold = new StagedArtifactHold(await PublishAsync($"race-{round}"), "job");
            var leases = _schema.NewLeaseStore();
            await leases.ClaimAsync(hold, _duration);
            await _schema.ExpireSessionAsync(hold.Session.SessionId);
            await leases.RenewAsync(hold, TimeSpan.FromMilliseconds(round < 4 ? 250 : 15));

            var renewal = Record.ExceptionAsync(() => _schema.NewLeaseStore().RenewAsync(hold, _duration));
            await Task.WhenAll(renewal, _schema.NewCleanupStore().ExpireDueAsync(StagedUploadSchema.Tombstone));

            var error = await renewal;
            if (error is null)
            {
                renewedCount++;
                (await StoredStateAsync(hold)).Should().Be("completed", "the holder was told it still has the artifact");
            }
            else
            {
                error.Should().BeOfType<StagedUploadException>()
                    .Which.Failure.Should().Be(StagedUploadFailure.LeaseNotHeld);
            }
        }

        renewedCount.Should().BeGreaterThan(0, "at least one renewal must succeed so the post-renewal state assertion runs");
    }

    private Task<string> StoredStateAsync(StagedArtifactHold hold)
        => _schema.ScalarAsync<string>($"SELECT state FROM {{schema}}.staged_upload_sessions WHERE session_id = '{hold.Session.SessionId}'");

    private async Task<StagedUploadSessionKey> BeginAsync(string idempotencyKey)
    {
        var request = StagedUploadSchema.Request("abcd"u8.ToArray()) with { IdempotencyKey = idempotencyKey };
        var beginning = await _schema.NewSessionStore().BeginAsync(request, new StagedUploadTerms(4, TimeSpan.FromHours(1), StagedUploadSchema.AmpleLimits));
        return new StagedUploadSessionKey(request.OwnerId, beginning.Session.SessionId);
    }

    private async Task<StagedUploadSessionKey> PublishAsync(string idempotencyKey)
    {
        var key = await BeginAsync(idempotencyKey);
        await _schema.NewSessionStore().CompleteAsync(key, new StagedUploadCompletion("content.1", StagedUploadSchema.Retention));
        return key;
    }
}
