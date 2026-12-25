// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Server.Features.Infrastructure.AuditLog;

internal sealed record AuditChainAnchorTarget(IAuditChainAnchorStore? Store, AuditChainKeySnapshot Keys);

// Records the verified chain head outside the database: in object storage when an anchor store is configured, and in
// the server log always.
internal sealed partial class AuditChainAnchorPublisher(
    AuditChainAnchorTarget target,
    AuditChainHeadPublication publication,
    ILogger<AuditChainAnchorPublisher> logger)
{
    private readonly IAuditChainAnchorStore? _store =
        AuditChainKeyMaterial.IsConfigured(target.Keys.Key) ? target.Store : null;

    public bool AwaitsHead => publication.AwaitsHead;

    public void ReportConfiguration()
    {
        if (_store is null)
        {
            LogNotConfigured(logger);
        }
    }

    public void ExpectHead()
    {
        if (_store is not null)
        {
            publication.Expect();
        }
    }

    // Only a head that verified against the stored one is published, so the stored head never moves back to a chain
    // that lost rows.
    public async Task PublishAsync(AuditIntegrityReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        RecordStoredHead(report.AnchorStatus);
        if (!report.Verified)
        {
            return;
        }

        if (report.Head is not { } head)
        {
            RecordEmptyLog(report.AnchorStatus);
            return;
        }

        LogVerifiedHead(logger, head.Sequence, head.AuditId, head.EntryHash);
        if (_store is null || report.AnchorStatus is not (AuditChainAnchorStatus.Checked or AuditChainAnchorStatus.NotPublished))
        {
            return;
        }

        if (report.AnchorStatus == AuditChainAnchorStatus.NotPublished)
        {
            LogFirstHead(logger, head.Sequence);
        }

        await WriteAsync(_store, head, cancellationToken).ConfigureAwait(false);
    }

    private void RecordStoredHead(AuditChainAnchorStatus status)
    {
        switch (status)
        {
            case AuditChainAnchorStatus.Unavailable:
                LogUnavailable(logger);
                publication.RecordFailure();
                break;
            case AuditChainAnchorStatus.Checked:
                publication.RecordFound();
                break;
            case AuditChainAnchorStatus.NotPublished:
                publication.RecordMissing();
                break;
        }
    }

    // A log without a numbered row has no head to publish yet.
    private void RecordEmptyLog(AuditChainAnchorStatus status)
    {
        if (status == AuditChainAnchorStatus.NotPublished)
        {
            publication.RecordUpToDate();
        }
    }

    private async Task WriteAsync(IAuditChainAnchorStore store, AuditChainHead head, CancellationToken cancellationToken)
    {
        try
        {
            var anchor = AuditChainAnchor.Sign(target.Keys.Key.Span, head, DateTimeOffset.UtcNow);
            if (!await store.WriteAsync(anchor, cancellationToken).ConfigureAwait(false))
            {
                LogNewerHeadKept(logger, head.Sequence);
            }

            publication.RecordUpToDate();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: a storage outage must not crash the host or mark the chain broken; the next pass
        // publishes again.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogPublishFailed(logger, ex);
            publication.RecordFailure();
        }
    }

    [LoggerMessage(EventId = 7335, Level = LogLevel.Warning, Message = "Publishing the verified audit chain head failed; the next pass publishes it again.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7336, Level = LogLevel.Warning, Message = "No external audit chain anchor is configured, so verification covers only the rows in the database. Configure AuditLog:ChainVerification:Key and S3 or Azure Blob file storage, and leave AuditLog:ChainVerification:AnchorEnabled on.")]
    private static partial void LogNotConfigured(ILogger logger);

    [LoggerMessage(EventId = 7337, Level = LogLevel.Warning, Message = "The published audit chain head could not be read; this pass verified only the rows in the database.")]
    private static partial void LogUnavailable(ILogger logger);

    [LoggerMessage(EventId = 7338, Level = LogLevel.Warning, Message = "No published audit chain head was found. Publishing the first one at chain_seq {Sequence}; expect this only when the anchor is first enabled.")]
    private static partial void LogFirstHead(ILogger logger, long sequence);

    [LoggerMessage(EventId = 7340, Level = LogLevel.Information, Message = "Kept the published audit chain head: it is further along the chain than chain_seq {Sequence}, verified by this pass.")]
    private static partial void LogNewerHeadKept(ILogger logger, long sequence);

    [LoggerMessage(EventId = 7339, Level = LogLevel.Information, Message = "Audit chain head verified at chain_seq {Sequence}, audit_id {AuditId}, entry_hash {EntryHash}.")]
    private static partial void LogVerifiedHead(ILogger logger, long sequence, long auditId, string entryHash);
}
