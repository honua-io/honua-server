// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Security.Cryptography;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

// The session store decides which completion wins. The lease only keeps replicas from copying the
// same large file twice, so losing it mid-copy is harmless.
internal sealed class StagedUploadCompleter(
    IStagedUploadSessionStore sessions,
    IStagedContentStore content,
    IOptions<StagedUploadOptions> options,
    IOptions<FileUploadSecurityOptions> security,
    ILeaseStore? leases = null)
{
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _leaseRenewal = TimeSpan.FromSeconds(20);

    public async Task<StagedArtifactReference> CompleteAsync(StagedUploadSessionKey key, CancellationToken cancellationToken)
    {
        if (await FindPublishedAsync(key, cancellationToken).ConfigureAwait(false) is { } published)
        {
            return published;
        }

        try
        {
            return await PublishUnderLeaseAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (StagedUploadException exception) when (!IsPermanent(exception.Failure))
        {
            // Another completion may have won while this one ran, and its cleanup removes the parts this one was reading.
            if (await FindPublishedAsync(key, cancellationToken).ConfigureAwait(false) is { } winner)
            {
                return winner;
            }

            throw;
        }
    }

    private async Task<StagedArtifactReference?> FindPublishedAsync(StagedUploadSessionKey key, CancellationToken cancellationToken)
    {
        var session = await sessions.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (session.State == StagedUploadState.Completed)
        {
            return StagedArtifactReference.For(session);
        }

        session.EnsureUploading();
        return null;
    }

    private async Task<StagedArtifactReference> PublishUnderLeaseAsync(StagedUploadSessionKey key, CancellationToken cancellationToken)
    {
        if (leases is null)
        {
            return await PublishAsync(key, cancellationToken).ConfigureAwait(false);
        }

        using var lease = new LeaseHolder(leases, $"staged-upload-complete:{key.SessionId:N}", _leaseDuration);
        if (!await lease.TryAcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new StagedUploadException(
                StagedUploadFailure.CompletionInProgress, "Another request is completing this upload. Retry shortly.");
        }

        using var published = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewal = lease.MaintainAsync(_leaseRenewal, published.Token);
        try
        {
            return await PublishAsync(key, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await published.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
            await lease.ReleaseAsync().ConfigureAwait(false);
        }
    }

    private async Task<StagedArtifactReference> PublishAsync(StagedUploadSessionKey key, CancellationToken cancellationToken)
    {
        var session = await sessions.GetAsync(key, cancellationToken).ConfigureAwait(false);
        session.EnsureUploading();
        if (!session.HasAllParts)
        {
            throw new StagedUploadException(StagedUploadFailure.Incomplete, "Some parts have not been uploaded.");
        }

        var startedAt = Stopwatch.GetTimestamp();
        var outcome = StagedUploadOutcome.Failed;
        try
        {
            var reference = await PublishPartsAsync(session, cancellationToken).ConfigureAwait(false);
            outcome = StagedUploadOutcome.Published;
            return reference;
        }
        catch (StagedUploadException exception) when (IsPermanent(exception.Failure))
        {
            outcome = StagedUploadOutcome.Rejected;
            // Aborting fails with InvalidState if another completion has already published this upload.
            await sessions.AbortAsync(key, options.Value.TombstoneRetention, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            StagedUploadMetrics.RecordCompletion(Stopwatch.GetElapsedTime(startedAt), outcome);
        }
    }

    // Acknowledged parts never change, so these failures would repeat on every attempt.
    private static bool IsPermanent(StagedUploadFailure failure)
        => failure is StagedUploadFailure.SizeMismatch or StagedUploadFailure.DigestMismatch or StagedUploadFailure.ContentRejected;

    private async Task<StagedArtifactReference> PublishPartsAsync(StagedUploadSession session, CancellationToken cancellationToken)
    {
        var assembled = await content.AssembleAsync(session.SessionId, session.Parts, cancellationToken).ConfigureAwait(false);
        var completed = await CommitAsync(session, assembled, cancellationToken).ConfigureAwait(false);
        if (completed.ContentKey != assembled.StorageKey)
        {
            await content.DiscardAsync(session.SessionId, assembled.StorageKey).ConfigureAwait(false);
        }

        return StagedArtifactReference.For(completed);
    }

    // An unexpected database failure leaves the file alone, because the completion may have committed.
    private async Task<StagedUploadSession> CommitAsync(
        StagedUploadSession session, StagedContentWrite assembled, CancellationToken cancellationToken)
    {
        try
        {
            await VerifyAsync(session, assembled, cancellationToken).ConfigureAwait(false);
            return await sessions.CompleteAsync(
                new StagedUploadSessionKey(session.Request.OwnerId, session.SessionId),
                new StagedUploadCompletion(assembled.StorageKey, options.Value.ArtifactRetention),
                cancellationToken).ConfigureAwait(false);
        }
        catch (StagedUploadException)
        {
            await content.DiscardAsync(session.SessionId, assembled.StorageKey).ConfigureAwait(false);
            throw;
        }
    }

    private async Task VerifyAsync(StagedUploadSession session, StagedContentWrite assembled, CancellationToken cancellationToken)
    {
        var request = session.Request;
        if (assembled.SizeBytes != request.SizeBytes)
        {
            throw new StagedUploadException(StagedUploadFailure.SizeMismatch, "The content does not have the declared size.");
        }

        if (!CryptographicOperations.FixedTimeEquals(assembled.Sha256, request.Sha256))
        {
            throw new StagedUploadException(StagedUploadFailure.DigestMismatch, "The uploaded content does not match its digest.");
        }

        if (!(await ScanAsync(session, assembled, cancellationToken).ConfigureAwait(false)).IsValid)
        {
            throw new StagedUploadException(StagedUploadFailure.ContentRejected, "The file content is not allowed.");
        }
    }

    private async Task<FileValidationResult> ScanAsync(
        StagedUploadSession session, StagedContentWrite assembled, CancellationToken cancellationToken)
    {
        try
        {
            return await FileUploadSecurity.ScanContentAsync(
                session.Request.FileName,
                FileUploadSecurity.ResolveScanLimit(assembled.SizeBytes, security.Value.MaxSecurityScanSizeBytes),
                () => content.OpenReadAsync(session.SessionId, assembled.StorageKey, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            throw StagedUploadException.StorageUnavailable();
        }
    }
}
