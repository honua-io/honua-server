// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.StagedUploads;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Honua.Tests.Shared.StagedUploadAssertions;

namespace Honua.Server.Tests.Features.StagedUploads;

// The upload services over real Postgres state and a real content store, with failures injected between
// the two. Each storage provider derives from this class, so every provider proves the same behaviour.
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public abstract partial class StagedUploadProcessingTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly byte[] _content = "abcdefghij"u8.ToArray();
    private static readonly IOptions<StagedUploadOptions> _options = Options.Create(new StagedUploadOptions { PartBytes = 4 });
    private readonly InMemoryLeaseStore _leases = new();
    private StagedUploadSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await StagedUploadSchema.CreateAsync(fixture);
        await PrepareStorageAsync();
    }

    public async Task DisposeAsync()
    {
        await _schema.DisposeAsync();
        await RemoveStorageAsync();
    }

    protected abstract IStagedContentStore NewContentStore();

    // The storage keys of every stored object whose name starts with the prefix, across all sessions.
    protected abstract Task<IReadOnlyList<string>> StorageKeysAsync(string namePrefix);

    protected abstract Task LosePartAsync(int partNumber);

    protected abstract Task PrepareStorageAsync();

    protected abstract Task RemoveStorageAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_ConcurrentReplicas_ReturnOneReferenceAndOneFile()
    {
        var key = await UploadAllPartsAsync();

        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => TryCompleteAsync(key)));

        attempts.OfType<StagedUploadException>().Should().OnlyContain(e => e.Failure == StagedUploadFailure.CompletionInProgress);
        attempts.OfType<StagedArtifactReference>().Distinct().Should().ContainSingle();
        (await StorageKeysAsync("content.")).Should().ContainSingle();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_CompetitorWithoutTheLease_LosesAndRemovesItsCopy()
    {
        var key = await UploadAllPartsAsync();
        StagedArtifactReference? winner = null;
        var racing = new InterceptedSessionStore(_schema.NewSessionStore())
        {
            BeforeComplete = async () => winner = await NewCompleter(_schema.NewSessionStore(), new InMemoryLeaseStore()).CompleteAsync(key, default),
        };

        var reference = await NewCompleter(racing).CompleteAsync(key, default);

        reference.Should().Be(winner);
        (await StorageKeysAsync("content.")).Should().ContainSingle();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_CrashAfterTheCommit_KeepsTheContentAndReplaysTheReference()
    {
        var key = await UploadAllPartsAsync();
        var crashing = new InterceptedSessionStore(_schema.NewSessionStore())
        {
            AfterComplete = () => throw new TimeoutException("connection lost after commit"),
        };
        await Assert.ThrowsAsync<TimeoutException>(() => NewCompleter(crashing).CompleteAsync(key, default));

        var reference = await NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default);

        (await NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default)).Should().Be(reference);
        (await ReadArtifactAsync(reference)).Should().Equal(_content);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_CrashBeforeTheCommit_CanBeRetried()
    {
        var key = await UploadAllPartsAsync();
        var crashing = new InterceptedSessionStore(_schema.NewSessionStore())
        {
            BeforeComplete = () => throw new TimeoutException("connection lost before commit"),
        };
        await Assert.ThrowsAsync<TimeoutException>(() => NewCompleter(crashing).CompleteAsync(key, default));

        var reference = await NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default);
        await NewMaintenance().RunOnceAsync();

        (await ReadArtifactAsync(reference)).Should().Equal(_content);
        (await StorageKeysAsync(string.Empty)).Should().ContainSingle("cleanup removes the parts and the abandoned copy");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_DeadlinePassesDuringTheJoin_StillPublishes()
    {
        var key = await UploadAllPartsAsync();
        var slow = new InterceptedSessionStore(_schema.NewSessionStore())
        {
            BeforeComplete = () => _schema.ExpireSessionAsync(key.SessionId),
        };

        var reference = await NewCompleter(slow).CompleteAsync(key, default);

        (await ReadArtifactAsync(reference)).Should().Equal(_content);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_SweptWhileJoining_IsExpiredAndKeepsNoCopy()
    {
        var key = await UploadAllPartsAsync();
        var swept = new InterceptedSessionStore(_schema.NewSessionStore())
        {
            BeforeComplete = async () =>
            {
                await _schema.ExpireSessionAsync(key.SessionId);
                await _schema.NewCleanupStore().ExpireDueAsync(StagedUploadSchema.Tombstone);
            },
        };

        await ShouldFailAsync(() => NewCompleter(swept).CompleteAsync(key, default), StagedUploadFailure.Expired);

        (await StorageKeysAsync("content.")).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_MissingPartsOrWrongDigest_LeavesNoContent()
    {
        var incomplete = await BeginAsync(StagedUploadSchema.Request(_content));
        await ShouldFailAsync(() => NewCompleter(_schema.NewSessionStore()).CompleteAsync(incomplete, default), StagedUploadFailure.Incomplete);

        var request = StagedUploadSchema.Request(_content) with { IdempotencyKey = "wrong-digest", Sha256 = new byte[32] };
        var mismatched = await UploadAllPartsAsync(request);

        await ShouldFailAsync(() => NewCompleter(_schema.NewSessionStore()).CompleteAsync(mismatched, default), StagedUploadFailure.DigestMismatch);
        (await StorageKeysAsync("content.")).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_AfterAPermanentFailure_ClosesTheSessionWithoutAssemblingAgain()
    {
        var key = await UploadAllPartsAsync(StagedUploadSchema.Request(_content) with { Sha256 = new byte[32] });
        var content = new CountingAssemblies(NewContentStore());
        var completer = NewCompleter(_schema.NewSessionStore(), content: content);

        await ShouldFailAsync(() => completer.CompleteAsync(key, default), StagedUploadFailure.DigestMismatch);
        await ShouldFailAsync(() => completer.CompleteAsync(key, default), StagedUploadFailure.InvalidState);

        content.Assemblies.Should().Be(1);
        await NewMaintenance().RunOnceAsync();
        (await StorageKeysAsync(string.Empty)).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_PartFileLost_FailsAsLostAndLeavesTheSessionToTheCaller()
    {
        var key = await UploadAllPartsAsync();
        await LosePartAsync(2);

        await ShouldFailAsync(() => NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default), StagedUploadFailure.ContentLost);

        (await StorageKeysAsync("content.")).Should().BeEmpty();
        (await _schema.NewSessionStore().GetAsync(key)).State.Should().Be(StagedUploadState.Uploading);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    public async Task UploadPart_CrashAfterTheAcknowledgement_IsReplayedWithoutASecondFile()
    {
        var key = await BeginAsync(StagedUploadSchema.Request(_content));
        var crashing = new InterceptedSessionStore(_schema.NewSessionStore())
        {
            AfterAcknowledge = () => throw new TimeoutException("connection lost after commit"),
        };
        await Assert.ThrowsAsync<TimeoutException>(() => UploadPartAsync(NewService(crashing), key, 1));

        var part = await UploadPartAsync(NewService(_schema.NewSessionStore()), key, 1);

        (await StorageKeysAsync("part-1.")).Should().Equal(part.StorageKey);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task Maintenance_StorageFailure_RetriesUntilTheFilesAreGone()
    {
        var key = await UploadAllPartsAsync();
        await NewService(_schema.NewSessionStore()).AbortAsync(key, default);

        await NewMaintenance(new FailingDeletes(NewContentStore())).RunOnceAsync();
        (await StorageKeysAsync(string.Empty)).Should().HaveCount(3);

        await NewMaintenance().RunOnceAsync();
        await NewMaintenance().RunOnceAsync();
        (await StorageKeysAsync(string.Empty)).Should().BeEmpty();
        (await _schema.NewSessionStore().GetAsync(key)).State.Should().Be(StagedUploadState.Aborted);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task Maintenance_OneSessionFails_CleansTheOthersAndRetriesIt()
    {
        var failing = await UploadAllPartsAsync();
        var healthy = await UploadAllPartsAsync(StagedUploadSchema.Request(_content) with { IdempotencyKey = "healthy" });
        await NewService(_schema.NewSessionStore()).AbortAsync(failing, default);
        await NewService(_schema.NewSessionStore()).AbortAsync(healthy, default);

        await NewMaintenance(new FailingSessionDeletes(NewContentStore(), failing.SessionId)).RunOnceAsync();
        (await StorageKeysAsync(string.Empty)).Should().HaveCount(3, "only the failing session's parts remain");

        await NewMaintenance().RunOnceAsync();
        (await StorageKeysAsync(string.Empty)).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task Maintenance_TombstoneEnded_RemovesLateFilesAndTheSession()
    {
        var key = await UploadAllPartsAsync();
        await _schema.ExpireSessionAsync(key.SessionId);
        await NewMaintenance().RunOnceAsync();
        (await StorageKeysAsync(string.Empty)).Should().BeEmpty();
        await NewContentStore().WritePartAsync(key.SessionId, new StagedPartContent(1, 4, new MemoryStream(_content[..4])));
        await _schema.EndTombstoneAsync(key.SessionId);

        await NewMaintenance().RunOnceAsync();

        (await StorageKeysAsync(string.Empty)).Should().BeEmpty();
        await ShouldFailAsync(() => _schema.NewSessionStore().GetAsync(key), StagedUploadFailure.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Lease_HeldPastExpiry_KeepsTheArtifactReadable()
    {
        var key = await UploadAllPartsAsync();
        var reference = await NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default);
        var claim = new StagedArtifactClaim(reference.Reference, StagedUploadSchema.Owner, "job-1");
        var leases = NewLeases();
        (await leases.ClaimAsync(claim, TimeSpan.FromMinutes(5))).Should().Be(new StagedArtifact(reference, "terrain.las"));
        await _schema.ExpireSessionAsync(key.SessionId);
        await NewMaintenance().RunOnceAsync();

        (await ReadAllAsync(await leases.OpenReadAsync(claim))).Should().Equal(_content);

        await leases.ReleaseAsync(claim);
        await NewMaintenance().RunOnceAsync();
        await NewMaintenance().RunOnceAsync();
        (await StorageKeysAsync(string.Empty)).Should().BeEmpty();
        await ShouldFailAsync(() => leases.ClaimAsync(claim, TimeSpan.FromMinutes(5)), StagedUploadFailure.Expired);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Lease_InvalidReferenceOrDuration_IsRefused()
    {
        var leases = NewLeases();
        var valid = new StagedArtifactClaim($"honua-staged:v1:{Guid.NewGuid():N}", StagedUploadSchema.Owner, "job");

        await ShouldFailAsync(
            () => leases.ClaimAsync(valid with { Reference = "/data/terrain.las" }, TimeSpan.FromMinutes(1)),
            StagedUploadFailure.InvalidRequest);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => leases.ClaimAsync(valid, TimeSpan.FromDays(1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => leases.RenewAsync(valid, TimeSpan.Zero));
    }

    private StagedUploadService NewService(IStagedUploadSessionStore sessions)
        => new(sessions, NewContentStore(), _options, Options.Create(new LimitsOptions()));

    private StagedUploadCompleter NewCompleter(
        IStagedUploadSessionStore sessions, ILeaseStore? leases = null, IStagedContentStore? content = null)
        => new(sessions, content ?? NewContentStore(), _options, Options.Create(new FileUploadSecurityOptions()), leases ?? _leases);

    private StagedUploadMaintenance NewMaintenance(IStagedContentStore? content = null)
        => new(_schema.NewCleanupStore(), content ?? NewContentStore(), _options, NullLogger<StagedUploadMaintenance>.Instance);

    private StagedArtifactLeases NewLeases() => new(_schema.NewLeaseStore(), NewContentStore(), _options);

    private async Task<StagedUploadSessionKey> BeginAsync(StagedUploadRequest request)
        => new(request.OwnerId, (await NewService(_schema.NewSessionStore()).BeginAsync(request, default)).Session.SessionId);

    private async Task<StagedUploadSessionKey> UploadAllPartsAsync(StagedUploadRequest? request = null)
    {
        var key = await BeginAsync(request ?? StagedUploadSchema.Request(_content));
        var service = NewService(_schema.NewSessionStore());
        await Task.WhenAll(Enumerable.Range(1, 3).Select(number => UploadPartAsync(service, key, number)));
        return key;
    }

    private static Task<StagedUploadPart> UploadPartAsync(StagedUploadService service, StagedUploadSessionKey key, int number)
    {
        var part = _content.Chunk(4).ElementAt(number - 1);
        return service.UploadPartAsync(
            key, new StagedPartUpload { PartNumber = number, Sha256 = System.Security.Cryptography.SHA256.HashData(part), DeclaredBytes = null, Content = new MemoryStream(part) }, default);
    }

    private async Task<object> TryCompleteAsync(StagedUploadSessionKey key)
    {
        try
        {
            return await NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default);
        }
        catch (StagedUploadException exception)
        {
            return exception;
        }
    }

    private async Task<byte[]> ReadArtifactAsync(StagedArtifactReference reference)
    {
        var claim = new StagedArtifactClaim(reference.Reference, reference.Submitter, "reader");
        await NewLeases().ClaimAsync(claim, TimeSpan.FromMinutes(1));
        return await ReadAllAsync(await NewLeases().OpenReadAsync(claim));
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        await using (stream)
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            return copy.ToArray();
        }
    }
}
