// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.StagedUploads.Domain;

public enum StagedUploadFailure
{
    InvalidRequest,
    NotFound,
    IdempotencyConflict,
    PartConflict,
    Incomplete,
    InvalidState,
    CompletionInProgress,
    Expired,
    TooLarge,
    DigestMismatch,
    SizeMismatch,
    ContentRejected,
    ContentLost,
    LeaseNotHeld,
    StorageUnavailable,
    InsufficientStorage,
    SessionLimitReached,
    StagedBytesLimitReached,
}

// Messages reach clients and logs, so they never carry paths, storage keys or provider errors.
public sealed class StagedUploadException(StagedUploadFailure failure, string message) : Exception(message)
{
    public StagedUploadFailure Failure { get; } = failure;

    public static StagedUploadException StorageUnavailable()
        => new(StagedUploadFailure.StorageUnavailable, "Staged upload storage is unavailable.");

    public static StagedUploadException InsufficientStorage()
        => new(StagedUploadFailure.InsufficientStorage, "Staged upload storage is full. Free space or lower the file size, then retry.");

    public static StagedUploadException SessionLimitReached()
        => new(StagedUploadFailure.SessionLimitReached, "Too many uploads are open on this server. Retry after some of them are completed, aborted or expired.");

    public static StagedUploadException StagedBytesLimitReached()
        => new(StagedUploadFailure.StagedBytesLimitReached, "The file does not fit in the space allowed for staged uploads. Retry after earlier uploads are removed.");

    public static StagedUploadException ContentLost()
        => new(StagedUploadFailure.ContentLost, "The uploaded content is no longer stored.");

    public static StagedUploadException PartLost()
        => new(StagedUploadFailure.ContentLost, "An uploaded part is no longer stored. Abort this session and start a new one.");
}
