// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Attachments;

internal sealed partial class PostgresAttachmentStore
{
    private readonly record struct AttachmentUpdateSpec
    {
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
        public required Attachment Attachment { get; init; }
        public required AttachmentKeywordChange Keywords { get; init; }
    }

    private readonly record struct AttachmentRowTarget(
        NpgsqlConnection Connection,
        NpgsqlTransaction? Transaction,
        CancellationToken CancellationToken);

    private string CreateAttachmentUpdateSql(string attachmentsTable) => $@"
            WITH previous AS (
                SELECT id, keywords, storage_path FROM {attachmentsTable}
                WHERE layer_id = $1 AND feature_id = $2 AND id = $3 FOR UPDATE
            ), updated AS (
                UPDATE {attachmentsTable} a
                SET filename = $4, content_type = $5, size = $6, storage_path = $7,
                    keywords = CASE WHEN $10 THEN $8 ELSE a.keywords END
                FROM previous p WHERE a.id = p.id AND a.layer_id = $1 AND a.feature_id = $2
                RETURNING a.id, a.feature_id, a.layer_id, a.filename, a.content_type, a.size,
                    a.created_at, a.storage_path, a.keywords, p.keywords AS previous_keywords,
                    p.storage_path AS previous_storage_path
            ), synced AS (
                UPDATE {NativeMetadataTable} m
                SET keywords = COALESCE(string_to_array(u.keywords, ','), ARRAY[]::text[])
                FROM updated u
                WHERE m.attachment_authority = $9 AND m.attachment_id = u.id
                    AND m.layer_id = u.layer_id AND m.feature_id = u.feature_id AND m.storage_path = u.storage_path
                    AND u.keywords IS DISTINCT FROM u.previous_keywords
            )
            SELECT * FROM updated";

    private async Task<(Attachment Updated, string PreviousStoragePath)> UpdateAttachmentRowAsync(
        AttachmentRowTarget target,
        AttachmentUpdateSpec spec)
    {
        var (connection, transaction, cancellationToken) = target;
        var tables = await ResolveTablesAsync(connection, transaction, false, cancellationToken).ConfigureAwait(false);
        var sql = CreateAttachmentUpdateSql(tables.Attachments);

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(spec.LayerId);
        command.Parameters.AddWithValue(spec.FeatureId);
        command.Parameters.AddWithValue(spec.Attachment.Id);
        command.Parameters.AddWithValue(spec.Attachment.Filename);
        command.Parameters.AddWithValue(spec.Attachment.ContentType);
        command.Parameters.AddWithValue(spec.Attachment.Size);
        command.Parameters.AddWithValue(spec.Attachment.StoragePath);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, spec.Keywords.Value ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(tables.Attachments);
        command.Parameters.AddWithValue(spec.Keywords.ShouldUpdate);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new ResourceNotFoundException($"Attachment {spec.Attachment.Id} not found for update");
        }

        return (ReadAttachment(reader), reader.GetString(10));
    }

    private async Task<(Attachment Updated, string PreviousStoragePath)> UpdateWithinQuotaAsync(
        AttachmentUpdateSpec spec,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var database = new AttachmentPublicationTransaction(connection, transaction, cancellationToken);
        await EnforceUploadQuotaAsync(database, spec.Attachment, excludedId: spec.Attachment.Id).ConfigureAwait(false);
        var result = await UpdateAttachmentRowAsync(new AttachmentRowTarget(connection, transaction, cancellationToken), spec).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<(Attachment Updated, string PreviousStoragePath)> UpdateAttachmentWithoutQuotaAsync(
        AttachmentUpdateSpec spec,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await UpdateAttachmentRowAsync(new AttachmentRowTarget(connection, null, cancellationToken), spec).ConfigureAwait(false);
    }

    public async Task<Attachment> ReplaceAsync(
        AttachmentReplacementRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        var existingAttachment = await GetAsync(request.LayerId, request.FeatureId, request.AttachmentId, cancellationToken).ConfigureAwait(false);
        if (!existingAttachment.HasValue)
        {
            throw new ResourceNotFoundException($"Attachment {request.AttachmentId} not found for update");
        }

        var existing = existingAttachment.Value;
        var sanitizedFilename = SanitizeFileName(request.Filename);
        var uploaded = await UploadReplacementBlobAsync(request, sanitizedFilename, cancellationToken).ConfigureAwait(false);
        var updatedAttachment = Attachment.Create(
            existing.Id, existing.FeatureId, existing.LayerId, sanitizedFilename,
            uploaded.ContentType, uploaded.SizeBytes, existing.CreatedAt, uploaded.FileId,
            request.Keywords.ShouldUpdate ? request.Keywords.Value : existing.Keywords);

        var (updated, previousStoragePath) = await CommitReplacementMetadataAsync(request, updatedAttachment, cancellationToken).ConfigureAwait(false);
        await DeleteSupersededBlobAsync(request, previousStoragePath, updated.StoragePath, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private async Task<CloudFile> UploadReplacementBlobAsync(
        AttachmentReplacementRequest request,
        string sanitizedFilename,
        CancellationToken cancellationToken)
    {
        var uploadResult = await RequireFileStorage().UploadAsync(new FileUploadRequest
        {
            Content = request.Content,
            FileName = sanitizedFilename,
            ContentType = request.ContentType,
            SizeBytes = request.Content.CanSeek ? request.Content.Length : null,
            Folder = BuildAttachmentFolder(request.LayerId, request.FeatureId)
        }, cancellationToken).ConfigureAwait(false);

        if (!uploadResult.Success || uploadResult.File == null)
        {
            var message = uploadResult.ErrorMessage ?? "Attachment upload failed.";
            AttachmentLog.AttachmentUploadFailed(_logger, request.LayerId, request.FeatureId, message);
            throw new InvalidOperationException(message);
        }

        return uploadResult.File;
    }

    private async Task<(Attachment Updated, string PreviousStoragePath)> CommitReplacementMetadataAsync(
        AttachmentReplacementRequest request,
        Attachment updatedAttachment,
        CancellationToken cancellationToken)
    {
        var spec = new AttachmentUpdateSpec
        {
            LayerId = request.LayerId,
            FeatureId = request.FeatureId,
            Attachment = updatedAttachment,
            Keywords = request.Keywords,
        };
        try
        {
            return _attachmentLimits is null
                ? await UpdateAttachmentWithoutQuotaAsync(spec, cancellationToken).ConfigureAwait(false)
                : await UpdateWithinQuotaAsync(spec, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception updateException) when (updateException is not OutOfMemoryException)
        {
            await QueueFailedUploadCleanupAsync(new FailedUploadCleanup
            {
                StoragePath = updatedAttachment.StoragePath,
                LayerId = request.LayerId,
                FeatureId = request.FeatureId,
                Operation = "replace metadata update failed",
                Failure = updateException
            }).ConfigureAwait(false);
            throw;
        }
    }

    private async Task DeleteSupersededBlobAsync(
        AttachmentReplacementRequest request,
        string previousStoragePath,
        string currentStoragePath,
        CancellationToken cancellationToken)
    {
        if (string.Equals(previousStoragePath, currentStoragePath, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var deleted = await RequireFileStorage().DeleteAsync(previousStoragePath, cancellationToken).ConfigureAwait(false);
            if (!deleted)
            {
                AttachmentLog.AttachmentFileMissing(_logger, previousStoragePath, request.LayerId, request.FeatureId);
            }
        }
        catch (OperationCanceledException ex)
        {
            await RecordFailedBlobDeleteAsync(new FailedBlobDelete
            {
                StoragePath = previousStoragePath,
                LayerId = request.LayerId,
                FeatureId = request.FeatureId,
                Reason = $"superseded-object delete was canceled after the metadata update committed ({ex.GetType().Name})"
            }).ConfigureAwait(false);
            throw;
        }
        // codeql[cs/catch-of-all-exceptions]: any storage failure becomes a persisted retry and orphan record so the committed metadata update is not rolled back
        catch (Exception ex)
        {
            AttachmentLog.AttachmentFileDeleteFailed(_logger, ex, previousStoragePath);
            await RecordFailedBlobDeleteAsync(new FailedBlobDelete
            {
                StoragePath = previousStoragePath,
                LayerId = request.LayerId,
                FeatureId = request.FeatureId,
                Reason = ex.Message
            }).ConfigureAwait(false);
        }
    }
}
