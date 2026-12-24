// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

internal sealed record StagedPartUpload
{
    public required int PartNumber { get; init; }

    public required byte[] Sha256 { get; init; }

    public required long? DeclaredBytes { get; init; }

    public required Stream Content { get; init; }
}

internal sealed class StagedUploadService(
    IStagedUploadSessionStore sessions,
    IStagedContentStore content,
    IOptions<StagedUploadOptions> options,
    IOptions<LimitsOptions> limits)
{
    internal const int MaxIdempotencyKeyBytes = 256;
    private const int MaxMediaTypeLength = 127;
    private static readonly char[] _pathSeparators = ['/', '\\'];

    public async Task<StagedUploadBeginning> BeginAsync(StagedUploadRequest request, CancellationToken cancellationToken)
    {
        ValidateMetadata(request);
        var policy = options.Value;
        // A part is one request body, so it must also fit the request size limit.
        var partBytes = (int)Math.Min(policy.PartBytes, limits.Value.Edits.MaxPayloadSize);
        if (request.SizeBytes > policy.MaxFileBytes || request.SizeBytes > (long)partBytes * StagedUploadOptions.MaxPartCount)
        {
            throw new StagedUploadException(StagedUploadFailure.TooLarge, "The file exceeds the maximum staged upload size.");
        }

        var limitsOnUploads = new StagedUploadLimits(policy.MaxOpenSessions, policy.MaxStagedBytes);
        try
        {
            return await sessions.BeginAsync(
                request, new StagedUploadTerms(partBytes, policy.SessionLifetime, limitsOnUploads), cancellationToken).ConfigureAwait(false);
        }
        catch (StagedUploadException exception)
            when (exception.Failure is StagedUploadFailure.SessionLimitReached or StagedUploadFailure.StagedBytesLimitReached)
        {
            StagedUploadMetrics.RecordLimitRejection(exception.Failure);
            throw;
        }
    }

    public Task<StagedUploadSession> GetAsync(StagedUploadSessionKey key, CancellationToken cancellationToken)
        => sessions.GetAsync(key, cancellationToken);

    public Task AbortAsync(StagedUploadSessionKey key, CancellationToken cancellationToken)
        => sessions.AbortAsync(key, options.Value.TombstoneRetention, cancellationToken);

    public async Task<StagedUploadPart> UploadPartAsync(
        StagedUploadSessionKey key, StagedPartUpload upload, CancellationToken cancellationToken)
    {
        var session = await sessions.GetAsync(key, cancellationToken).ConfigureAwait(false);
        EnsureAccepting(session, upload);
        if (session.Parts.FirstOrDefault(part => part.Number == upload.PartNumber) is { } acknowledged)
        {
            if (!CryptographicOperations.FixedTimeEquals(acknowledged.Sha256, upload.Sha256))
            {
                throw new StagedUploadException(StagedUploadFailure.PartConflict, "This part was already uploaded with different content.");
            }

            StagedUploadMetrics.RecordRetried(acknowledged.SizeBytes);
            return acknowledged;
        }

        var written = await WritePartAsync(session, upload, cancellationToken).ConfigureAwait(false);
        return await AcknowledgeAsync(key, upload, written).ConfigureAwait(false);
    }

    private async Task<StagedContentWrite> WritePartAsync(
        StagedUploadSession session, StagedPartUpload upload, CancellationToken cancellationToken)
    {
        await using var received = new UploadByteCounter(upload.Content);
        try
        {
            var part = new StagedPartContent(upload.PartNumber, session.ExpectedPartBytes(upload.PartNumber), received);
            return await content.WritePartAsync(session.SessionId, part, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            StagedUploadMetrics.RecordRetried(received.BytesRead);
            throw;
        }
    }

    // The bytes are already durable here, so the outcome is recorded even when the client has gone. An
    // unexpected database failure leaves the file alone, because its acknowledgement may have committed.
    private async Task<StagedUploadPart> AcknowledgeAsync(StagedUploadSessionKey key, StagedPartUpload upload, StagedContentWrite written)
    {
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(written.Sha256, upload.Sha256))
            {
                throw new StagedUploadException(StagedUploadFailure.DigestMismatch, "The part content does not match its digest.");
            }

            var part = new StagedUploadPart { Number = upload.PartNumber, SizeBytes = written.SizeBytes, Sha256 = written.Sha256, StorageKey = written.StorageKey };
            var winner = await sessions.AcknowledgePartAsync(key, part, CancellationToken.None).ConfigureAwait(false);
            if (winner.StorageKey == written.StorageKey)
            {
                StagedUploadMetrics.RecordAccepted(written.SizeBytes);
                return winner;
            }

            StagedUploadMetrics.RecordRetried(written.SizeBytes);
            await content.DiscardAsync(key.SessionId, written.StorageKey).ConfigureAwait(false);
            return winner;
        }
        catch (StagedUploadException)
        {
            StagedUploadMetrics.RecordRetried(written.SizeBytes);
            await content.DiscardAsync(key.SessionId, written.StorageKey).ConfigureAwait(false);
            throw;
        }
    }

    private static void EnsureAccepting(StagedUploadSession session, StagedPartUpload upload)
    {
        session.EnsureUploading();
        if (upload.PartNumber < 1 || upload.PartNumber > session.PartCount)
        {
            throw new StagedUploadException(StagedUploadFailure.InvalidRequest, "The part number is outside this upload.");
        }

        if (upload.DeclaredBytes is { } declared && declared != session.ExpectedPartBytes(upload.PartNumber))
        {
            throw new StagedUploadException(StagedUploadFailure.SizeMismatch, "The content does not have the declared size.");
        }
    }

    private static void ValidateMetadata(StagedUploadRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey)
            || request.IdempotencyKey.Contains('\0')
            || Encoding.UTF8.GetByteCount(request.IdempotencyKey) > MaxIdempotencyKeyBytes)
        {
            throw InvalidRequest("One non-empty Idempotency-Key of at most 256 bytes is required.");
        }

        if (request.FileName.IndexOfAny(_pathSeparators) >= 0 || !FileUploadSecurity.ValidateFileName(request.FileName).IsValid)
        {
            throw InvalidRequest("fileName must be a plain file name of at most 255 characters, with no path, reserved characters or executable type.");
        }

        if (!IsMediaType(request.MediaType))
        {
            throw InvalidRequest("mediaType must be a type/subtype without parameters.");
        }

        if (request.SizeBytes <= 0 || request.Sha256.Length != SHA256.HashSizeInBytes)
        {
            throw InvalidRequest("sizeBytes must be positive and sha256 must be 64 hexadecimal characters.");
        }
    }

    private static bool IsMediaType(string value)
        => value.Length <= MaxMediaTypeLength
            && System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(value, out var parsed)
            && parsed.Parameters.Count == 0
            && string.Equals(parsed.MediaType, value, StringComparison.Ordinal);

    private static StagedUploadException InvalidRequest(string message) => new(StagedUploadFailure.InvalidRequest, message);
}
