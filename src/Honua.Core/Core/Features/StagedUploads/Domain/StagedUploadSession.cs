// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.StagedUploads.Domain;

public enum StagedUploadState { Uploading, Completed, Aborted, Expired }

public sealed record StagedUploadRequest
{
    public required string OwnerId { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string FileName { get; init; }
    public required string MediaType { get; init; }
    public required long SizeBytes { get; init; }
    public required byte[] Sha256 { get; init; }
}

// Limits on all sessions together, checked only when a session is created.
public readonly record struct StagedUploadLimits(int MaxOpenSessions, long MaxStagedBytes);

// Server policy fixed when the session is created; a later configuration change never alters an open session.
public readonly record struct StagedUploadTerms(int PartSizeBytes, TimeSpan Lifetime, StagedUploadLimits Limits);

public readonly record struct StagedUploadSessionKey(string OwnerId, Guid SessionId);

public sealed record StagedUploadBeginning
{
    public required StagedUploadSession Session { get; init; }

    // True when the idempotency key named a session that already existed, so no session was created.
    public required bool IsReplay { get; init; }
}

// The storage key names one write attempt relative to the session; it is never an absolute path or a URL.
public sealed record StagedUploadPart
{
    public required int Number { get; init; }

    public required long SizeBytes { get; init; }

    public required byte[] Sha256 { get; init; }

    public required string StorageKey { get; init; }
}

public sealed record StagedUploadSession
{
    public required Guid SessionId { get; init; }
    public required StagedUploadRequest Request { get; init; }
    public required int PartSizeBytes { get; init; }
    public required StagedUploadState State { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public string? ContentKey { get; init; }
    public IReadOnlyList<StagedUploadPart> Parts { get; init; } = [];

    public int PartCount => CountParts(Request.SizeBytes, PartSizeBytes);

    public bool HasAllParts => Parts.Count == PartCount;

    public long ExpectedPartBytes(int partNumber)
        => partNumber == PartCount ? Request.SizeBytes - ((long)PartSizeBytes * (PartCount - 1)) : PartSizeBytes;

    public void EnsureUploading()
    {
        if (State == StagedUploadState.Expired)
        {
            throw new StagedUploadException(StagedUploadFailure.Expired, "Upload session has expired.");
        }

        if (State != StagedUploadState.Uploading)
        {
            throw new StagedUploadException(StagedUploadFailure.InvalidState, "Upload session is no longer accepting content.");
        }
    }

    public static int CountParts(long sizeBytes, int partSizeBytes)
        => checked((int)(((sizeBytes - 1) / partSizeBytes) + 1));
}
