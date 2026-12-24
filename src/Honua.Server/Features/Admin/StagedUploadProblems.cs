// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin;

internal static class StagedUploadProblems
{
    private const int ShortRetrySeconds = 5;
    private const int SlotRetrySeconds = 60;

    // Exception messages are fixed text with no path, key or provider detail, so they are safe to return.
    public static IResult From(HttpContext context, StagedUploadException exception)
    {
        var (status, title, code) = Describe(exception.Failure);
        var retryAfterSeconds = RetryAfterSeconds(exception.Failure);
        if (retryAfterSeconds is { } seconds)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return ProblemDetailsHelpers.CreateProblem(
            context, ProblemDetailsHelpers.AdminType, status, title, exception.Message, code, retryAfterSeconds is not null, retryAfterSeconds);
    }

    internal static int? RetryAfterSeconds(StagedUploadFailure failure) => failure switch
    {
        StagedUploadFailure.CompletionInProgress or StagedUploadFailure.StorageUnavailable => ShortRetrySeconds,
        StagedUploadFailure.SessionLimitReached => SlotRetrySeconds,
        _ => null,
    };

    internal static (int Status, string Title, string Code) Describe(StagedUploadFailure failure) => failure switch
    {
        StagedUploadFailure.InvalidRequest => (StatusCodes.Status400BadRequest, "Invalid upload request", "upload.invalid_request"),
        StagedUploadFailure.NotFound => (StatusCodes.Status404NotFound, "Upload session not found", "upload.not_found"),
        StagedUploadFailure.IdempotencyConflict => (StatusCodes.Status409Conflict, "Idempotency key conflict", "upload.idempotency_conflict"),
        StagedUploadFailure.PartConflict => (StatusCodes.Status409Conflict, "Upload part conflict", "upload.part_conflict"),
        StagedUploadFailure.Incomplete => (StatusCodes.Status409Conflict, "Upload incomplete", "upload.incomplete"),
        StagedUploadFailure.InvalidState => (StatusCodes.Status409Conflict, "Upload session closed", "upload.invalid_state"),
        StagedUploadFailure.CompletionInProgress =>
            (StatusCodes.Status409Conflict, "Upload completion in progress", "upload.completion_in_progress"),
        StagedUploadFailure.LeaseNotHeld => (StatusCodes.Status409Conflict, "Artifact lease not held", "upload.lease_not_held"),
        StagedUploadFailure.Expired => (StatusCodes.Status410Gone, "Upload session expired", "upload.expired"),
        StagedUploadFailure.TooLarge => (StatusCodes.Status413PayloadTooLarge, "Upload too large", "upload.too_large"),
        StagedUploadFailure.DigestMismatch => (StatusCodes.Status422UnprocessableEntity, "Digest mismatch", "upload.digest_mismatch"),
        StagedUploadFailure.SizeMismatch => (StatusCodes.Status422UnprocessableEntity, "Size mismatch", "upload.size_mismatch"),
        StagedUploadFailure.ContentRejected => (StatusCodes.Status422UnprocessableEntity, "Content rejected", "upload.content_rejected"),
        StagedUploadFailure.ContentLost => (StatusCodes.Status410Gone, "Uploaded content lost", "upload.content_lost"),
        StagedUploadFailure.StorageUnavailable =>
            (StatusCodes.Status503ServiceUnavailable, "Upload storage unavailable", "upload.storage_unavailable"),
        StagedUploadFailure.InsufficientStorage =>
            (StatusCodes.Status507InsufficientStorage, "Insufficient upload storage", "upload.insufficient_storage"),
        StagedUploadFailure.SessionLimitReached =>
            (StatusCodes.Status429TooManyRequests, "Too many open uploads", "upload.session_limit"),
        StagedUploadFailure.StagedBytesLimitReached =>
            (StatusCodes.Status507InsufficientStorage, "Staged upload limit reached", "upload.staged_bytes_limit"),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown staged upload failure."),
    };
}
