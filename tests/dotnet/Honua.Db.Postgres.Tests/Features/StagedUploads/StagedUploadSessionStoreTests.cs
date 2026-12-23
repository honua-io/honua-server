// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;
using Npgsql;
using static Honua.Tests.Shared.StagedUploadAssertions;

namespace Honua.Db.Postgres.Tests.Features.StagedUploads;

[Collection("Database")]
public sealed class StagedUploadSessionStoreTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly StagedUploadTerms _terms = new(PartSizeBytes: 4, Lifetime: TimeSpan.FromHours(1), StagedUploadSchema.AmpleLimits);
    private static readonly byte[] _content = "abcdefghij"u8.ToArray();
    private StagedUploadSchema _schema = null!;

    public async Task InitializeAsync() => _schema = await StagedUploadSchema.CreateAsync(fixture);

    public async Task DisposeAsync() => await _schema.DisposeAsync();

    [IntegrationTest]
    public async Task Begin_SameRequestAfterRestart_ReturnsTheSameSessionWithItsParts()
    {
        var request = StagedUploadSchema.Request(_content);
        var first = await _schema.NewSessionStore().BeginAsync(request, _terms);
        await _schema.NewSessionStore().AcknowledgePartAsync(KeyOf(first), StagedUploadSchema.Part(1, "abcd"u8.ToArray(), "part-1.a"));

        var replay = await _schema.NewSessionStore().BeginAsync(request, new StagedUploadTerms(2, TimeSpan.FromMinutes(1), StagedUploadSchema.AmpleLimits));

        first.IsReplay.Should().BeFalse();
        replay.IsReplay.Should().BeTrue();
        replay.Session.SessionId.Should().Be(first.Session.SessionId);
        replay.Session.PartSizeBytes.Should().Be(4, "policy changes never alter an open session");
        replay.Session.Parts.Select(part => part.Number).Should().Equal(1);
    }

    [IntegrationTest]
    public async Task Begin_ConcurrentSameRequest_CreatesOneSession()
    {
        var request = StagedUploadSchema.Request(_content);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _schema.NewSessionStore().BeginAsync(request, _terms)));

        results.Select(result => result.Session.SessionId).Distinct().Should().ContainSingle();
        results.Count(result => !result.IsReplay).Should().Be(1);
    }

    [IntegrationTest]
    public async Task Begin_AnyChangedRequestField_IsAnIdempotencyConflict()
    {
        var request = StagedUploadSchema.Request(_content);
        await _schema.NewSessionStore().BeginAsync(request, _terms);
        StagedUploadRequest[] changed =
        [
            request with { FileName = "other.las" },
            request with { MediaType = "image/tiff" },
            request with { SizeBytes = request.SizeBytes + 1 },
            request with { Sha256 = new byte[32] },
        ];

        foreach (var variant in changed)
        {
            await ShouldFailAsync(() => _schema.NewSessionStore().BeginAsync(variant, _terms), StagedUploadFailure.IdempotencyConflict);
        }
    }

    [IntegrationTest]
    public async Task EveryOperation_OfAnotherOwner_IsNotFound()
    {
        var store = _schema.NewSessionStore();
        var foreign = KeyOf(await BeginAsync()) with { OwnerId = "intruder" };

        await ShouldFailAsync(() => store.GetAsync(foreign), StagedUploadFailure.NotFound);
        await ShouldFailAsync(() => store.AcknowledgePartAsync(foreign, StagedUploadSchema.Part(1, "abcd"u8.ToArray(), "x")), StagedUploadFailure.NotFound);
        await ShouldFailAsync(() => store.CompleteAsync(foreign, new StagedUploadCompletion("x", StagedUploadSchema.Retention)), StagedUploadFailure.NotFound);
        await ShouldFailAsync(() => store.AbortAsync(foreign, StagedUploadSchema.Tombstone), StagedUploadFailure.NotFound);
    }

    [IntegrationTest]
    public async Task AcknowledgePart_ConcurrentRetries_KeepOneStorageKeyAndRejectChangedContent()
    {
        var key = KeyOf(await BeginAsync());
        var content = "abcd"u8.ToArray();

        var winners = await Task.WhenAll(Enumerable.Range(0, 8).Select(attempt =>
            _schema.NewSessionStore().AcknowledgePartAsync(key, StagedUploadSchema.Part(1, content, $"part-1.{attempt}"))));

        winners.Select(part => part.StorageKey).Distinct().Should().ContainSingle();
        await ShouldFailAsync(
            () => _schema.NewSessionStore().AcknowledgePartAsync(key, StagedUploadSchema.Part(1, "abcx"u8.ToArray(), "part-1.z")),
            StagedUploadFailure.PartConflict);
        (await _schema.NewSessionStore().GetAsync(key)).Parts.Should().ContainSingle()
            .Which.StorageKey.Should().Be(winners[0].StorageKey);
    }

    [IntegrationTest]
    public async Task Complete_ConcurrentAttempts_PublishOneContentKeyThatNeverChanges()
    {
        var key = KeyOf(await BeginAsync());

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(attempt => _schema.NewSessionStore()
            .CompleteAsync(key, new StagedUploadCompletion($"content.{attempt}", StagedUploadSchema.Retention))));
        var replay = await _schema.NewSessionStore().CompleteAsync(key, new StagedUploadCompletion("content.late", StagedUploadSchema.Retention));

        results.Append(replay).Select(session => session.ContentKey).Distinct().Should().ContainSingle();
        results.Append(replay).Select(StagedArtifactReference.For).Distinct().Should().ContainSingle();
        await ShouldFailAsync(
            () => _schema.NewSessionStore().AcknowledgePartAsync(key, StagedUploadSchema.Part(1, "abcd"u8.ToArray(), "late")),
            StagedUploadFailure.InvalidState);
        await ShouldFailAsync(() => _schema.NewSessionStore().AbortAsync(key, StagedUploadSchema.Tombstone), StagedUploadFailure.InvalidState);
    }

    [IntegrationTest]
    public async Task Abort_Repeated_SucceedsAndRefusesFurtherWork()
    {
        var store = _schema.NewSessionStore();
        var key = KeyOf(await BeginAsync());

        await store.AbortAsync(key, StagedUploadSchema.Tombstone);
        await store.AbortAsync(key, StagedUploadSchema.Tombstone);

        (await store.GetAsync(key)).State.Should().Be(StagedUploadState.Aborted);
        await ShouldFailAsync(
            () => store.CompleteAsync(key, new StagedUploadCompletion("x", StagedUploadSchema.Retention)), StagedUploadFailure.InvalidState);
    }

    [IntegrationTest]
    public async Task ExpiredSession_BeforeAnySweep_RefusesPartsButCommitsACompletionAlreadyUnderway()
    {
        var store = _schema.NewSessionStore();
        var key = KeyOf(await BeginAsync());
        await _schema.ExpireSessionAsync(key.SessionId);

        (await store.GetAsync(key)).State.Should().Be(StagedUploadState.Expired);
        await ShouldFailAsync(() => store.AcknowledgePartAsync(key, StagedUploadSchema.Part(1, "abcd"u8.ToArray(), "x")), StagedUploadFailure.Expired);
        (await store.CompleteAsync(key, new StagedUploadCompletion("x", StagedUploadSchema.Retention))).State
            .Should().Be(StagedUploadState.Completed);
    }

    [IntegrationTest]
    public async Task ExpiredSession_AfterTheSweep_RefusesCompletion()
    {
        var store = _schema.NewSessionStore();
        var key = KeyOf(await BeginAsync());
        await _schema.ExpireSessionAsync(key.SessionId);
        await _schema.NewCleanupStore().ExpireDueAsync(StagedUploadSchema.Tombstone);

        await ShouldFailAsync(() => store.CompleteAsync(key, new StagedUploadCompletion("x", StagedUploadSchema.Retention)), StagedUploadFailure.Expired);
    }

    [IntegrationTest]
    public async Task PendingCleanup_RowsAlreadyAttempted_ComeAfterRowsNotYetTried()
    {
        var cleanups = _schema.NewCleanupStore();
        var first = KeyOf(await BeginAsync());
        await _schema.NewSessionStore().AbortAsync(first, StagedUploadSchema.Tombstone);
        (await cleanups.ListPendingCleanupAsync()).Select(cleanup => cleanup.SessionId).Should().Equal(first.SessionId);
        var second = KeyOf(await _schema.NewSessionStore().BeginAsync(StagedUploadSchema.Request(_content) with { IdempotencyKey = "second" }, _terms));
        await _schema.NewSessionStore().AbortAsync(second, StagedUploadSchema.Tombstone);

        var listed = await cleanups.ListPendingCleanupAsync();

        listed.Select(cleanup => cleanup.SessionId).Should().StartWith(second.SessionId).And.Contain(first.SessionId);
    }

    [IntegrationTest]
    public async Task UnknownSessions_AreThoseWithNoRow()
    {
        var known = KeyOf(await BeginAsync());
        var unknown = Guid.NewGuid();

        var listed = await _schema.NewCleanupStore().ListUnknownSessionsAsync([known.SessionId, unknown]);

        listed.Should().Equal(unknown);
    }

    [IntegrationTest]
    public async Task Migration_Reapplied_KeepsRowsAndEnforcesCompletedContent()
    {
        var key = KeyOf(await BeginAsync());

        await _schema.ApplyMigrationAsync();

        (await _schema.NewSessionStore().GetAsync(key)).State.Should().Be(StagedUploadState.Uploading);
        var violation = await Assert.ThrowsAsync<PostgresException>(
            () => _schema.ExecuteTemplateAsync("UPDATE {schema}.staged_upload_sessions SET state = 'completed'"));
        violation.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    private Task<StagedUploadBeginning> BeginAsync()
        => _schema.NewSessionStore().BeginAsync(StagedUploadSchema.Request(_content), _terms);

    private static StagedUploadSessionKey KeyOf(StagedUploadBeginning beginning)
        => new(StagedUploadSchema.Owner, beginning.Session.SessionId);
}
