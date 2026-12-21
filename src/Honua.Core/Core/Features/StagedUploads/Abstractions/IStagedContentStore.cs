// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Core.Features.StagedUploads.Abstractions;

public sealed record StagedPartContent(int PartNumber, long SizeBytes, Stream Content);

public sealed record StagedContentWrite(string StorageKey, long SizeBytes, byte[] Sha256);

// The provider seam. Each write goes to a new attempt key and is durable when the call returns, a
// failed write leaves nothing behind, and deleting something already gone succeeds. Provider failures
// surface as StorageUnavailable with no provider detail; a full store surfaces as InsufficientStorage.
public interface IStagedContentStore
{
    Task<StagedContentWrite> WritePartAsync(Guid sessionId, StagedPartContent part, CancellationToken cancellationToken = default);

    // Joins the parts in order without buffering the file and returns the digest of the joined content.
    // A part that is no longer stored fails as ContentLost, because a retry cannot bring it back.
    Task<StagedContentWrite> AssembleAsync(Guid sessionId, IReadOnlyList<StagedUploadPart> parts, CancellationToken cancellationToken = default);

    // Content that is missing or no longer the content written fails as ContentLost.
    Task<Stream> OpenReadAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default);

    Task DeleteAllExceptAsync(Guid sessionId, string retainedStorageKey, CancellationToken cancellationToken = default);

    Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

// A store whose session folders can outlive their rows, for example after a crash between a write and
// its acknowledgement. Lists the sessions whose content has not changed for at least the given age.
public interface IStagedContentInventory
{
    Task<IReadOnlyList<Guid>> ListSessionsUnchangedForAsync(TimeSpan age, CancellationToken cancellationToken = default);
}
