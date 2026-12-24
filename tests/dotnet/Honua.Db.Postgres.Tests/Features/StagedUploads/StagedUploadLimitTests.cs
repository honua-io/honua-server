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

// Every store instance stands for another server process, so these limits hold across servers.
[Collection("Database")]
public sealed class StagedUploadLimitTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int FileBytes = 10;
    private static readonly StagedUploadLimits _twoSessions = StagedUploadSchema.AmpleLimits with { MaxOpenSessions = 2 };
    private static readonly StagedUploadLimits _twoFiles = StagedUploadSchema.AmpleLimits with { MaxStagedBytes = 2 * FileBytes };
    private StagedUploadSchema _schema = null!;

    public async Task InitializeAsync() => _schema = await StagedUploadSchema.CreateAsync(fixture);

    public async Task DisposeAsync() => await _schema.DisposeAsync();

    [IntegrationTest]
    public async Task Begin_BeyondTheSessionLimit_IsRefusedForEveryOwnerButReplaysTheOpenOnes()
    {
        var first = await BeginAsync("first", _twoSessions);
        await BeginAsync(Request("second") with { OwnerId = "another-owner" }, _twoSessions);

        await ShouldFailAsync(() => BeginAsync("third", _twoSessions), StagedUploadFailure.SessionLimitReached);

        var replay = await BeginAsync("first", _twoSessions);
        replay.IsReplay.Should().BeTrue();
        replay.Session.SessionId.Should().Be(first.Session.SessionId);
        (await SessionCountAsync()).Should().Be(2, "a refused request leaves no session");
    }

    [IntegrationTest]
    public async Task Begin_AfterASessionClosed_TakesItsSlot()
    {
        var limits = StagedUploadSchema.AmpleLimits with { MaxOpenSessions = 1 };
        var aborted = await BeginAsync("aborted", limits);
        await _schema.NewSessionStore().AbortAsync(KeyOf(aborted), StagedUploadSchema.Tombstone);
        var completed = await BeginAsync("completed", limits);
        await _schema.NewSessionStore().CompleteAsync(KeyOf(completed), new StagedUploadCompletion("content", StagedUploadSchema.Retention));
        var expired = await BeginAsync("expired", limits);
        await _schema.ExpireSessionAsync(expired.Session.SessionId);

        await BeginAsync("open", limits);

        await ShouldFailAsync(() => BeginAsync("refused", limits), StagedUploadFailure.SessionLimitReached);
    }

    [IntegrationTest]
    public async Task Begin_BytesAtTheLimit_AreAcceptedAndOneMoreIsRefused()
    {
        await BeginAsync("first", _twoFiles);

        await ShouldFailAsync(() => BeginAsync(Request("larger") with { SizeBytes = FileBytes + 1 }, _twoFiles), StagedUploadFailure.StagedBytesLimitReached);
        await BeginAsync("exact", _twoFiles);
        await ShouldFailAsync(() => BeginAsync(Request("one-byte") with { SizeBytes = 1 }, _twoFiles), StagedUploadFailure.StagedBytesLimitReached);
    }

    [IntegrationTest]
    public async Task Begin_BytesOfClosedSessions_CountUntilTheirFilesAreRemoved()
    {
        var limits = StagedUploadSchema.AmpleLimits with { MaxStagedBytes = FileBytes };
        var aborted = await BeginAsync("aborted", limits);
        await _schema.NewSessionStore().AbortAsync(KeyOf(aborted), StagedUploadSchema.Tombstone);
        await ShouldFailAsync(() => BeginAsync("next", limits), StagedUploadFailure.StagedBytesLimitReached);
        await CleanAsync();

        var published = await BeginAsync("next", limits);
        await _schema.NewSessionStore().CompleteAsync(KeyOf(published), new StagedUploadCompletion("content", StagedUploadSchema.Retention));
        await CleanAsync();

        await ShouldFailAsync(() => BeginAsync("last", limits), StagedUploadFailure.StagedBytesLimitReached);
    }

    [IntegrationTest]
    public async Task Begin_BytesOfAnExpiredSession_CountUntilItIsSwept()
    {
        var limits = StagedUploadSchema.AmpleLimits with { MaxStagedBytes = FileBytes };
        var expired = await BeginAsync("expired", limits);
        await _schema.ExpireSessionAsync(expired.Session.SessionId);
        await ShouldFailAsync(() => BeginAsync("next", limits), StagedUploadFailure.StagedBytesLimitReached);

        await _schema.NewCleanupStore().ExpireDueAsync(StagedUploadSchema.Tombstone);
        await ShouldFailAsync(() => BeginAsync("next", limits), StagedUploadFailure.StagedBytesLimitReached);
        await CleanAsync();

        await BeginAsync("next", limits);
    }

    [IntegrationTest]
    public async Task Begin_ConcurrentServersRacingForTheLastSlot_AdmitExactlyOne()
    {
        await BeginAsync("first", _twoSessions);

        var outcomes = await RaceAsync(_twoSessions);

        outcomes.Count(failure => failure is null).Should().Be(1);
        outcomes.OfType<StagedUploadFailure>().Should().HaveCount(outcomes.Count - 1).And.OnlyContain(f => f == StagedUploadFailure.SessionLimitReached);
        (await SessionCountAsync()).Should().Be(2);
    }

    [IntegrationTest]
    public async Task Begin_ConcurrentServersRacingForTheLastBytes_AdmitExactlyOne()
    {
        await BeginAsync("first", _twoFiles);

        var outcomes = await RaceAsync(_twoFiles);

        outcomes.Count(failure => failure is null).Should().Be(1);
        outcomes.OfType<StagedUploadFailure>().Should().OnlyContain(failure => failure == StagedUploadFailure.StagedBytesLimitReached);
        (await SessionCountAsync()).Should().Be(2);
    }

    [IntegrationTest]
    public async Task OldestPendingAge_CountsFromTheCloseOfTheOldestUncleanedSession()
    {
        var cleanups = _schema.NewCleanupStore();
        var closed = await BeginAsync("closed", StagedUploadSchema.AmpleLimits);
        (await cleanups.GetOldestPendingAgeAsync(StagedUploadSchema.Tombstone)).Should().BeNull("an open session is not an orphan");
        await _schema.NewSessionStore().AbortAsync(KeyOf(closed), StagedUploadSchema.Tombstone);
        await _schema.ExecuteTemplateAsync("UPDATE {schema}.staged_upload_sessions SET purge_after = purge_after - interval '3 hours'");

        var age = await cleanups.GetOldestPendingAgeAsync(StagedUploadSchema.Tombstone);

        age.Should().BeCloseTo(TimeSpan.FromHours(3), TimeSpan.FromMinutes(5));
        await CleanAsync();
        (await cleanups.GetOldestPendingAgeAsync(StagedUploadSchema.Tombstone)).Should().BeNull();
    }

    private async Task<IReadOnlyList<StagedUploadFailure?>> RaceAsync(StagedUploadLimits limits)
    {
        using var start = new ManualResetEventSlim();
        var racers = Enumerable.Range(0, 12).Select(racer => Task.Run(async () =>
        {
            start.Wait();
            try
            {
                await BeginAsync($"racer-{racer}", limits);
                return (StagedUploadFailure?)null;
            }
            catch (StagedUploadException exception)
            {
                return exception.Failure;
            }
        })).ToList();
        start.Set();
        return await Task.WhenAll(racers);
    }

    private async Task CleanAsync()
    {
        var cleanups = _schema.NewCleanupStore();
        foreach (var cleanup in await cleanups.ListPendingCleanupAsync())
        {
            await cleanups.MarkCleanedAsync(cleanup);
        }
    }

    private Task<long> SessionCountAsync() => _schema.ScalarAsync<long>("SELECT count(*) FROM {schema}.staged_upload_sessions");

    private Task<StagedUploadBeginning> BeginAsync(string idempotencyKey, StagedUploadLimits limits)
        => BeginAsync(Request(idempotencyKey), limits);

    private Task<StagedUploadBeginning> BeginAsync(StagedUploadRequest request, StagedUploadLimits limits)
        => _schema.NewSessionStore().BeginAsync(
            request, new StagedUploadTerms(PartSizeBytes: 4, TimeSpan.FromHours(1), limits));

    private static StagedUploadRequest Request(string idempotencyKey)
        => StagedUploadSchema.Request(new byte[FileBytes]) with { IdempotencyKey = idempotencyKey };

    private static StagedUploadSessionKey KeyOf(StagedUploadBeginning beginning)
        => new(beginning.Session.Request.OwnerId, beginning.Session.SessionId);
}
