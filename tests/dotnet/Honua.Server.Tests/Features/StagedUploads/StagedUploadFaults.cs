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

internal abstract class DelegatingContentStore(IStagedContentStore inner) : IStagedContentStore
{
    public Task<StagedContentWrite> WritePartAsync(Guid sessionId, StagedPartContent part, CancellationToken cancellationToken = default)
        => inner.WritePartAsync(sessionId, part, cancellationToken);

    public virtual Task<StagedContentWrite> AssembleAsync(
        Guid sessionId, IReadOnlyList<StagedUploadPart> parts, CancellationToken cancellationToken = default)
        => inner.AssembleAsync(sessionId, parts, cancellationToken);

    public virtual Task<Stream> OpenReadAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => inner.OpenReadAsync(sessionId, storageKey, cancellationToken);

    public virtual Task DeleteAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => inner.DeleteAsync(sessionId, storageKey, cancellationToken);

    public virtual Task DeleteAllExceptAsync(Guid sessionId, string retainedStorageKey, CancellationToken cancellationToken = default)
        => inner.DeleteAllExceptAsync(sessionId, retainedStorageKey, cancellationToken);

    public virtual Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => inner.DeleteAllAsync(sessionId, cancellationToken);
}

internal sealed class CountingAssemblies(IStagedContentStore inner) : DelegatingContentStore(inner)
{
    public int Assemblies { get; private set; }

    public override Task<StagedContentWrite> AssembleAsync(
        Guid sessionId, IReadOnlyList<StagedUploadPart> parts, CancellationToken cancellationToken = default)
    {
        Assemblies++;
        return base.AssembleAsync(sessionId, parts, cancellationToken);
    }
}

internal sealed class FailingDeletes(IStagedContentStore inner) : DelegatingContentStore(inner)
{
    public override Task DeleteAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => throw StagedUploadException.StorageUnavailable();

    public override Task DeleteAllExceptAsync(Guid sessionId, string retainedStorageKey, CancellationToken cancellationToken = default)
        => throw StagedUploadException.StorageUnavailable();

    public override Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default) => throw StagedUploadException.StorageUnavailable();
}

internal sealed class FailingSessionDeletes(IStagedContentStore inner, Guid failingSessionId) : DelegatingContentStore(inner)
{
    public override Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => sessionId == failingSessionId
            ? throw new InvalidOperationException("The store refused this session.")
            : base.DeleteAllAsync(sessionId, cancellationToken);
}

internal sealed class ReadFault
{
    public Func<Stream, Stream> Apply { get; set; } = content => content;
}

internal sealed class FaultyReads(IStagedContentStore inner, ReadFault fault) : DelegatingContentStore(inner)
{
    public override async Task<Stream> OpenReadAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => fault.Apply(await base.OpenReadAsync(sessionId, storageKey, cancellationToken));
}

internal sealed class BrokenStream : MemoryStream
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => ValueTask.FromException<int>(new IOException("the disk failed"));
}

internal sealed class StorageOutage
{
    public bool IsActive { get; set; }
}

internal sealed class InterruptibleDeletes(IStagedContentStore inner, StorageOutage outage) : DelegatingContentStore(inner)
{
    public override Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => outage.IsActive ? throw StagedUploadException.StorageUnavailable() : base.DeleteAllAsync(sessionId, cancellationToken);
}
