// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Attachments.Domain;

namespace Honua.Db.Postgres.Features.Attachments;

internal sealed partial class PostgresAttachmentStore
{
    private readonly record struct RetiredBlob
    {
        public required string StoragePath { get; init; }
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
        public required string CommittedChange { get; init; }
    }

    // The statement that retired the object also queued it, so maintenance deletes it when this attempt does not.
    private async Task DeleteRetiredBlobAsync(RetiredBlob retired, CancellationToken cancellationToken)
    {
        try
        {
            if (!await RequireFileStorage().DeleteAsync(retired.StoragePath, cancellationToken).ConfigureAwait(false))
            {
                // ICloudFileStorage.DeleteAsync returns false when the object was not found. The row no longer names it
                // either, so the stores agree and an orphan record would be a false positive.
                AttachmentLog.AttachmentFileMissing(_logger, retired.StoragePath, retired.LayerId, retired.FeatureId);
            }
        }
        catch (OperationCanceledException ex)
        {
            await RecordFailedRetirementAsync(retired,
                $"storage delete was canceled after the {retired.CommittedChange} committed ({ex.GetType().Name})").ConfigureAwait(false);
            throw;
        }
        // codeql[cs/catch-of-all-exceptions]: any storage failure becomes a persisted retry and orphan record so the committed metadata change is not rolled back
        catch (Exception ex)
        {
            AttachmentLog.AttachmentFileDeleteFailed(_logger, ex, retired.StoragePath);
            await RecordFailedRetirementAsync(retired, ex.Message).ConfigureAwait(false);
            return;
        }

        await DequeueRetiredBlobAsync(retired.StoragePath).ConfigureAwait(false);
    }

    private Task RecordFailedRetirementAsync(RetiredBlob retired, string reason)
        => RecordFailedBlobDeleteAsync(new FailedBlobDelete
        {
            StoragePath = retired.StoragePath,
            LayerId = retired.LayerId,
            FeatureId = retired.FeatureId,
            Reason = reason
        });

    private async Task DequeueRetiredBlobAsync(string storagePath)
    {
        using var timeout = new CancellationTokenSource(CompensationCleanupTimeout);
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(timeout.Token).ConfigureAwait(false);
            var tables = await ResolveTablesAsync(connection, null, true, timeout.Token).ConfigureAwait(false);
            await RemovePendingCleanupAsync(new CleanupContext(connection, tables, timeout.Token), storagePath).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AttachmentLog.AttachmentCleanupFailed(_logger, ex, storagePath);
        }
    }
}
