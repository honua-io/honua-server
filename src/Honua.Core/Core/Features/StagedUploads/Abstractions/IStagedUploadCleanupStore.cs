// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Core.Features.StagedUploads.Abstractions;

// RetainedContentKey is set only for a completed session, whose published content must survive the cleanup.
public sealed record StagedUploadCleanup(Guid SessionId, StagedUploadState State, string? RetainedContentKey);

// Every query returns a bounded batch; the next sweep continues where this one stopped.
public interface IStagedUploadCleanupStore
{
    Task ExpireDueAsync(TimeSpan tombstoneRetention, CancellationToken cancellationToken = default);

    // Rows least recently attempted come first, so a row that keeps failing cannot hold back the rest.
    Task<IReadOnlyList<StagedUploadCleanup>> ListPendingCleanupAsync(CancellationToken cancellationToken = default);

    Task MarkCleanedAsync(StagedUploadCleanup cleanup, CancellationToken cancellationToken = default);

    // Null when no closed or completed session still has files to remove.
    Task<TimeSpan?> GetOldestPendingAgeAsync(TimeSpan tombstoneRetention, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> ListPurgeableAsync(CancellationToken cancellationToken = default);

    Task PurgeAsync(Guid sessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> ListUnknownSessionsAsync(IReadOnlyList<Guid> sessionIds, CancellationToken cancellationToken = default);
}
