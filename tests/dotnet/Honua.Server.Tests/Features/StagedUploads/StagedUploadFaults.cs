// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Server.Tests.Features.StagedUploads;

// Runs a hook before or after the database decides, which is where a crash or a rival request matters.
internal sealed class InterceptedSessionStore(IStagedUploadSessionStore inner) : IStagedUploadSessionStore
{
    public Func<Task> BeforeComplete { get; init; } = () => Task.CompletedTask;

    public Action AfterComplete { get; init; } = () => { };

    public Action AfterAcknowledge { get; init; } = () => { };

    public Task<StagedUploadBeginning> BeginAsync(
        StagedUploadRequest request, StagedUploadTerms terms, CancellationToken cancellationToken = default)
        => inner.BeginAsync(request, terms, cancellationToken);

    public Task<StagedUploadSession> GetAsync(StagedUploadSessionKey key, CancellationToken cancellationToken = default)
        => inner.GetAsync(key, cancellationToken);

    public async Task<StagedUploadPart> AcknowledgePartAsync(
        StagedUploadSessionKey key, StagedUploadPart part, CancellationToken cancellationToken = default)
    {
        var acknowledged = await inner.AcknowledgePartAsync(key, part, cancellationToken);
        AfterAcknowledge();
        return acknowledged;
    }

    public async Task<StagedUploadSession> CompleteAsync(
        StagedUploadSessionKey key, StagedUploadCompletion completion, CancellationToken cancellationToken = default)
    {
        await BeforeComplete();
        var completed = await inner.CompleteAsync(key, completion, cancellationToken);
        AfterComplete();
        return completed;
    }

    public Task AbortAsync(StagedUploadSessionKey key, TimeSpan tombstoneRetention, CancellationToken cancellationToken = default)
        => inner.AbortAsync(key, tombstoneRetention, cancellationToken);
}

internal sealed class FailingDeletes(IStagedContentStore inner) : IStagedContentStore
{
    public Task<StagedContentWrite> WritePartAsync(Guid sessionId, StagedPartContent part, CancellationToken cancellationToken = default)
        => inner.WritePartAsync(sessionId, part, cancellationToken);

    public Task<StagedContentWrite> AssembleAsync(
        Guid sessionId, IReadOnlyList<StagedUploadPart> parts, CancellationToken cancellationToken = default)
        => inner.AssembleAsync(sessionId, parts, cancellationToken);

    public Task<Stream> OpenReadAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => inner.OpenReadAsync(sessionId, storageKey, cancellationToken);

    public Task DeleteAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default) => throw Unavailable();

    public Task DeleteAllExceptAsync(Guid sessionId, string retainedStorageKey, CancellationToken cancellationToken = default)
        => throw Unavailable();

    public Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default) => throw Unavailable();

    private static StagedUploadException Unavailable()
        => new(StagedUploadFailure.StorageUnavailable, "Staged upload storage is unavailable.");
}
