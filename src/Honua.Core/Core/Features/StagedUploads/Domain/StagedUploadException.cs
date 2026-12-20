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
}

// Messages reach clients and logs, so they never carry paths, storage keys or provider errors.
public sealed class StagedUploadException(StagedUploadFailure failure, string message) : Exception(message)
{
    public StagedUploadFailure Failure { get; } = failure;
}
