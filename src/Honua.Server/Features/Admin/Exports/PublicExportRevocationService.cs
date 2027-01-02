// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.SharedCaching;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Features.Admin.Exports;

// Durable revocation state machine for public Exports:
// Requested -> ObjectsDeleted -> CatalogRewritten -> InvalidationCreated(id) -> Completed.
// Persisted before every step so a crash between any two steps resumes cleanly on restart.
internal sealed partial class PublicExportRevocationService(
    PublicExportRevocationDependencies deps,
    ILogger<PublicExportRevocationService> logger,
    TimeProvider? timeProvider = null) : IPublicExportAccessChangeListener
{
    internal const string ReasonAccessRestricted = "access-restricted";
    internal const string ReasonPolicyUnverified = "policy-unverified";
    internal const string ReasonUnpublished = "unpublished";
    internal const string DistributionIdSetting = "SharedCache:CloudFront:DistributionId";

    internal static readonly TimeSpan PollTimeout = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan[] RetryBackoffs =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15)
    ];

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task<PublicExportRevocationRecord> RevokeUnpublishedAsync(
        string publicationId,
        string? changeId,
        CancellationToken cancellationToken)
        => RequestRevocationAsync(
            new PublicExportRevocationRequest(
                publicationId,
                ReasonUnpublished,
                string.IsNullOrWhiteSpace(changeId) ? ResolveCurrentChangeId() : changeId),
            cancellationToken);

    public async Task<PublicExportRevocationRecord> RequestRevocationAsync(
        PublicExportRevocationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PublicationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);

        if (deps.Destination is null)
        {
            return CreateRevocationRecord(request, PublicExportRevocationState.Completed);
        }

        using var turn = await PublicExportPublicationTurn.EnterAsync(request.PublicationId, cancellationToken).ConfigureAwait(false);
        var existing = await FindPendingAsync(request.PublicationId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var current = await ReopenIfPromotedAgainAsync(existing, cancellationToken).ConfigureAwait(false);
            return await AdvanceInTurnAsync(current, cancellationToken).ConfigureAwait(false);
        }

        var record = CreateRevocationRecord(request, PublicExportRevocationState.Requested);
        await deps.StateStore.SaveRevocationAsync(record, cancellationToken).ConfigureAwait(false);
        return await AdvanceInTurnAsync(record, cancellationToken).ConfigureAwait(false);
    }

    // A promoted record exists again only if the export was promoted after this revocation deleted the
    // last copy, so the new copy must go through the delete step too, as a fresh run with its own timeout.
    private async Task<PublicExportRevocationRecord> ReopenIfPromotedAgainAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        if (record.State == PublicExportRevocationState.Requested
            || await deps.StateStore.GetPromotedAsync(record.PublicationId, cancellationToken).ConfigureAwait(false) is null)
        {
            return record;
        }

        var now = _timeProvider.GetUtcNow();
        var reopened = record with
        {
            State = PublicExportRevocationState.Requested,
            InvalidationId = null,
            CreatedAt = now,
            UpdatedAt = now,
            AttemptCount = 0,
            NextAttemptAt = null,
            LastError = null
        };
        await deps.StateStore.SaveRevocationAsync(reopened, cancellationToken).ConfigureAwait(false);
        return reopened;
    }

    // A promotion goes ahead only once no earlier revocation of the same export is pending: resumed
    // after the copy, its delete step would remove the new public copy. The promotion holds the
    // publication's turn from this call until its copy is recorded.
    public async Task<bool> TryCompletePendingAsync(string publicationId, CancellationToken cancellationToken)
    {
        var pending = deps.Destination is null
            ? null
            : await FindPendingAsync(publicationId, cancellationToken).ConfigureAwait(false);
        if (pending is null)
        {
            return true;
        }

        return !IsBackingOff(pending, _timeProvider.GetUtcNow())
            && (await AdvanceInTurnAsync(pending, cancellationToken).ConfigureAwait(false)).State == PublicExportRevocationState.Completed;
    }

    internal async Task<bool> HasPendingAsync(string publicationId, CancellationToken cancellationToken)
        => deps.Destination is not null
            && await FindPendingAsync(publicationId, cancellationToken).ConfigureAwait(false) is not null;

    private async Task<PublicExportRevocationRecord?> FindPendingAsync(string publicationId, CancellationToken cancellationToken)
    {
        var pending = await deps.StateStore.ListPendingRevocationsAsync(cancellationToken).ConfigureAwait(false);
        return pending.FirstOrDefault(item => string.Equals(item.PublicationId, publicationId, StringComparison.Ordinal));
    }

    private PublicExportRevocationRecord CreateRevocationRecord(
        PublicExportRevocationRequest request,
        PublicExportRevocationState state)
    {
        var now = _timeProvider.GetUtcNow();
        return new PublicExportRevocationRecord
        {
            RevocationId = $"rev-{Guid.NewGuid():N}",
            PublicationId = request.PublicationId,
            Reason = request.Reason,
            ChangeId = string.IsNullOrWhiteSpace(request.ChangeId) ? CdnPurgeCause.NoRequest : request.ChangeId,
            State = state,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    public async Task ResumePendingAsync(CancellationToken cancellationToken)
    {
        if (deps.Destination is null)
        {
            return;
        }

        var pending = await deps.StateStore.ListPendingRevocationsAsync(cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        foreach (var record in pending.Where(record => !IsBackingOff(record, now)))
        {
            await AdvanceAsync(record, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsBackingOff(PublicExportRevocationRecord record, DateTimeOffset now)
        => record.NextAttemptAt is { } next && next > now;

    public async Task<PublicExportRevocationRecord> AdvanceAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var turn = await PublicExportPublicationTurn.EnterAsync(record.PublicationId, cancellationToken).ConfigureAwait(false);
        return await AdvanceInTurnAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PublicExportRevocationRecord> AdvanceInTurnAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        if (deps.Destination is null || record.State == PublicExportRevocationState.Completed)
        {
            return record;
        }

        var current = record;
        try
        {
            while (current.State != PublicExportRevocationState.Completed)
            {
                if (await MovedOnSinceReadAsync(current, cancellationToken).ConfigureAwait(false) is { } stored)
                {
                    return stored;
                }

                var next = await ExecuteNextStepAsync(current, cancellationToken).ConfigureAwait(false);
                if (next.State == current.State)
                {
                    return next;
                }

                current = next;
            }

            return current;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogRevocationStepFailed(logger, current.RevocationId, current.PublicationId, current.State, exception);
            return await RecordFailureAsync(current, exception.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    // A sweep advances records it listed earlier; a concurrent promotion may have completed one since, and
    // replaying its delete step from the stale copy would remove the newly promoted public copy.
    private async Task<PublicExportRevocationRecord?> MovedOnSinceReadAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        var stored = await deps.StateStore.GetRevocationAsync(record.RevocationId, cancellationToken).ConfigureAwait(false);
        return stored is null || stored.State != record.State || stored.UpdatedAt != record.UpdatedAt
            ? stored ?? record
            : null;
    }

    private Task<PublicExportRevocationRecord> ExecuteNextStepAsync(
        PublicExportRevocationRecord current,
        CancellationToken cancellationToken)
        => current.State switch
        {
            PublicExportRevocationState.Requested => DeleteObjectsAsync(current, cancellationToken),
            PublicExportRevocationState.ObjectsDeleted => RewriteCatalogAsync(current, cancellationToken),
            PublicExportRevocationState.CatalogRewritten => CreateInvalidationAsync(current, cancellationToken),
            PublicExportRevocationState.InvalidationCreated => PollInvalidationAsync(current, cancellationToken),
            _ => Task.FromResult(current)
        };

    private async Task<PublicExportRevocationRecord> DeleteObjectsAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        await deps.Destination!.DeletePublicationAsync(record.PublicationId, cancellationToken).ConfigureAwait(false);
        await deps.StateStore.DeletePromotedAsync(record.PublicationId, cancellationToken).ConfigureAwait(false);

        var updated = record with
        {
            State = PublicExportRevocationState.ObjectsDeleted,
            UpdatedAt = _timeProvider.GetUtcNow(),
            NextAttemptAt = null,
            LastError = null
        };
        await deps.StateStore.SaveRevocationAsync(updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private async Task<PublicExportRevocationRecord> RewriteCatalogAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        await PublicExportCatalogWriter.RewriteAsync(
            new PublicExportCatalogRewriteRequest { StateStore = deps.StateStore, Destination = deps.Destination!, ExcludePublicationId = record.PublicationId },
            cancellationToken).ConfigureAwait(false);

        var updated = record with
        {
            State = PublicExportRevocationState.CatalogRewritten,
            UpdatedAt = _timeProvider.GetUtcNow(),
            NextAttemptAt = null,
            LastError = null
        };
        await deps.StateStore.SaveRevocationAsync(updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private async Task<PublicExportRevocationRecord> CreateInvalidationAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        string[] paths =
        [
            $"/{PublicPublicationDestination.PublicationPrefix(record.PublicationId)}*",
            $"/{PublicPublicationDestination.RootCatalogKey}"
        ];
        var result = await deps.CdnInvalidation.InvalidateNowAsync(
            paths,
            cancellationToken,
            CdnPurgeCause.Admin(record.ChangeId)).ConfigureAwait(false);

        if (result.Outcome == CdnInvalidationOutcome.NotConfigured)
        {
            return await MarkCompletedAsync(record, cancellationToken).ConfigureAwait(false);
        }

        if (result.Outcome != CdnInvalidationOutcome.Submitted || string.IsNullOrWhiteSpace(result.Detail))
        {
            var detail = $"CDN invalidation returned {result.Outcome}" +
                (string.IsNullOrWhiteSpace(result.Detail) ? string.Empty : $" ({result.Detail})");
            return await RecordFailureAsync(record, detail, cancellationToken).ConfigureAwait(false);
        }

        var distributionId = deps.Configuration[DistributionIdSetting]?.Trim();
        var updated = record with
        {
            State = PublicExportRevocationState.InvalidationCreated,
            InvalidationId = result.Detail,
            DistributionId = string.IsNullOrWhiteSpace(distributionId) ? null : distributionId,
            UpdatedAt = _timeProvider.GetUtcNow(),
            NextAttemptAt = null,
            LastError = null
        };
        await deps.StateStore.SaveRevocationAsync(updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private async Task<PublicExportRevocationRecord> PollInvalidationAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        if (deps.StatusReader is null || string.IsNullOrWhiteSpace(record.InvalidationId) || string.IsNullOrWhiteSpace(record.DistributionId))
        {
            return await MarkCompletedAsync(record, cancellationToken).ConfigureAwait(false);
        }

        var status = await deps.StatusReader.ReadAsync(
            new CdnInvalidationReceipt(record.DistributionId, record.InvalidationId),
            cancellationToken).ConfigureAwait(false);

        if (status.Status is CdnInvalidationStatus.Completed or CdnInvalidationStatus.NotConfigured)
        {
            return await MarkCompletedAsync(record, cancellationToken).ConfigureAwait(false);
        }

        if (status.Status == CdnInvalidationStatus.Pending)
        {
            return await HandlePendingPollAsync(record, cancellationToken).ConfigureAwait(false);
        }

        var detail = string.IsNullOrWhiteSpace(status.Detail)
            ? "CDN invalidation status check failed."
            : $"CDN invalidation status check failed ({status.Detail}).";
        return await RecordFailureAsync(record, detail, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PublicExportRevocationRecord> HandlePendingPollAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (now - record.CreatedAt >= PollTimeout)
        {
            return await RecordFailureAsync(record, "CDN invalidation did not complete within the expected window.", cancellationToken)
                .ConfigureAwait(false);
        }

        var deferred = record with
        {
            AttemptCount = record.AttemptCount + 1,
            UpdatedAt = now,
            NextAttemptAt = now + NextBackoff(record.AttemptCount)
        };
        await deps.StateStore.SaveRevocationAsync(deferred, cancellationToken).ConfigureAwait(false);
        return deferred;
    }

    private async Task<PublicExportRevocationRecord> MarkCompletedAsync(
        PublicExportRevocationRecord record,
        CancellationToken cancellationToken)
    {
        var completed = record with
        {
            State = PublicExportRevocationState.Completed,
            UpdatedAt = _timeProvider.GetUtcNow(),
            NextAttemptAt = null,
            LastError = null
        };
        await deps.StateStore.SaveRevocationAsync(completed, cancellationToken).ConfigureAwait(false);
        return completed;
    }

    private async Task<PublicExportRevocationRecord> RecordFailureAsync(
        PublicExportRevocationRecord record,
        string detail,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var failed = record with
        {
            AttemptCount = record.AttemptCount + 1,
            UpdatedAt = now,
            NextAttemptAt = now + NextBackoff(record.AttemptCount),
            LastError = detail
        };
        await deps.StateStore.SaveRevocationAsync(failed, cancellationToken).ConfigureAwait(false);
        await deps.OpsNotifier.NotifyRevocationFailedAsync(failed, detail, cancellationToken).ConfigureAwait(false);
        return failed;
    }

    private string ResolveCurrentChangeId()
        => deps.HttpContextAccessor?.HttpContext is { } context
            ? AuditContextResolver.ResolveCorrelationId(context)
            : CdnPurgeCause.NoRequest;

    internal static TimeSpan NextBackoff(int attemptCount)
        => RetryBackoffs[Math.Clamp(attemptCount, 0, RetryBackoffs.Length - 1)];

    [LoggerMessage(EventId = 10340, Level = LogLevel.Warning,
        Message = "Public export revocation {RevocationId} for {PublicationId} failed at step {State}; retrying.")]
    private static partial void LogRevocationStepFailed(
        ILogger logger, string revocationId, string publicationId, PublicExportRevocationState state, Exception exception);
}
