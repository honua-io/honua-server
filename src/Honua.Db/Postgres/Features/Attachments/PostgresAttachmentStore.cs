// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Attachments;

internal sealed partial class PostgresAttachmentStore : IAttachmentStore, IImportedAttachmentStore, IFeatureAttachmentCleanup, IAttachmentNativeMetadataStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ICloudFileStorage? _fileStorage;
    private readonly ILogger<PostgresAttachmentStore> _logger;
    private readonly IAttachmentOrphanLedger? _orphanLedger;
    private readonly AttachmentLimits? _attachmentLimits;
    private readonly string _configuredSchema;
    private readonly string _canonicalSchema;
    private readonly string _featureTable;
    private readonly PostgresAttachmentMigrationContract? _migrationContract;

    public PostgresAttachmentStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ICloudFileStorage? fileStorage,
        ILogger<PostgresAttachmentStore> logger,
        string? schemaName = null,
        IAttachmentOrphanLedger? orphanLedger = null,
        AttachmentLimits? attachmentLimits = null,
        PostgresAttachmentMigrationContract? migrationContract = null,
        AttachmentStoreSchemaOptions? schemaOptions = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        // Null is a database-only host. Feature-store resolution includes this store for
        // row cleanup and must not require object storage that the host never registered.
        _fileStorage = fileStorage;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _orphanLedger = orphanLedger;
        _attachmentLimits = attachmentLimits;
        _ = Infrastructure.SchemaSearchPath.QualifyTable("attachments", schemaName);
        _configuredSchema = string.IsNullOrWhiteSpace(schemaName)
            ? PostgresSchemaConfiguration.DefaultMetadataSchema : schemaName;
        _canonicalSchema = string.IsNullOrWhiteSpace(schemaOptions?.CanonicalSchemaName) ? _configuredSchema : schemaOptions.CanonicalSchemaName;
        _ = SchemaSearchPath.ValidateAndQuote(_canonicalSchema);
        _migrationContract = migrationContract;
        var featureSchema = PostgresSchemaConfiguration.ResolveFeatureStoreSchema(
            schemaOptions is not null ? schemaOptions.FeatureSchemaName : schemaName);
        _featureTable = SchemaSearchPath.QualifyTable("features", featureSchema);
    }

    private ICloudFileStorage RequireFileStorage()
        => _fileStorage ?? throw new InvalidOperationException(
            "Object storage is not configured. Register ICloudFileStorage before using attachment blobs.");

    private async Task<(string Attachments, string Cleanup)> ResolveTablesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, bool requireImportCleanup,
        CancellationToken cancellationToken)
    {
        var contract = _migrationContract ?? throw new InvalidOperationException("Attachment migration identities were not supplied by the host.");
        var physical = await PostgresAttachmentSchema.ResolveAsync(
            connection, _canonicalSchema, contract, transaction, requireImportCleanup: requireImportCleanup,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!string.Equals(_configuredSchema, _canonicalSchema, StringComparison.Ordinal))
        {
            var overridden = await PostgresAttachmentSchema.ResolveAsync(
                connection, _configuredSchema, contract, transaction, requireImportCleanup: requireImportCleanup,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!string.Equals(physical, overridden, StringComparison.Ordinal))
            {
                throw new AttachmentSchemaBindingException("The explicit attachment schema resolves to a different canonical physical authority.");
            }
        }
        return (Infrastructure.SchemaSearchPath.QualifyTable("attachments", physical),
            Infrastructure.SchemaSearchPath.QualifyTable("import_attachment_cleanup", physical));
    }

    private async Task RecordOrphanAsync(
        string storagePath,
        int layerId,
        long featureId,
        AttachmentOrphanKind kind,
        string? reason)
    {
        if (_orphanLedger == null)
        {
            return;
        }

        try
        {
            await _orphanLedger.RecordAsync(
                new AttachmentOrphan(storagePath, layerId, featureId, kind, DateTimeOffset.UtcNow, reason),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AttachmentLog.AttachmentCleanupFailed(_logger, ex, storagePath);
        }
    }

    public async Task<Attachment?> GetAsync(int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveTablesAsync(connection, null, false, cancellationToken).ConfigureAwait(false);
        var sql = $@"
            SELECT id, feature_id, layer_id, filename, content_type, size, created_at, storage_path, keywords
            FROM {tables.Attachments}
            WHERE layer_id = $1 AND feature_id = $2 AND id = $3";

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(featureId);
        command.Parameters.AddWithValue(attachmentId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadAttachment(reader);
    }

    internal const int DefaultMaxAttachmentsPerFeature = BoundedReadLimits.DefaultMaxRows;

    internal static string BuildListSql(string attachmentsTable) => $@"
            SELECT id, feature_id, layer_id, filename, content_type, size, created_at, storage_path, keywords
            FROM {attachmentsTable}
            WHERE layer_id = $1 AND feature_id = $2
            ORDER BY created_at DESC
            LIMIT $3";

    public async Task<Attachment[]> ListAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveTablesAsync(connection, null, false, cancellationToken).ConfigureAwait(false);
        var sql = BuildListSql(tables.Attachments);

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(featureId);
        BoundedReadLimits.ConfigurePositional(command, DefaultMaxAttachmentsPerFeature);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var attachments = new List<Attachment>();
        while (await reader.ReadAsync(cancellationToken))
        {
            attachments.Add(ReadAttachment(reader));
        }

        BoundedReadLimits.EnsureWithinLimit(attachments.Count, DefaultMaxAttachmentsPerFeature, "Feature attachment list");
        return attachments.ToArray();
    }

    public async Task<Attachment> CreateAsync(int layerId, long featureId, Attachment attachment, CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await InsertAttachmentAsync(connection, transaction: null, layerId, featureId, attachment, cancellationToken)
            .ConfigureAwait(false);
    }

    private readonly record struct AttachmentUpdateSpec
    {
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
        public required Attachment Attachment { get; init; }
        public required AttachmentKeywordChange Keywords { get; init; }
    }

    public async Task<Attachment> UpdateAsync(int layerId, long featureId, Attachment attachment, CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        var spec = new AttachmentUpdateSpec
        {
            LayerId = layerId,
            FeatureId = featureId,
            Attachment = attachment,
            Keywords = AttachmentKeywordChange.Set(attachment.Keywords),
        };
        var (updated, _) = await UpdateAttachmentWithoutQuotaAsync(spec, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private readonly record struct AttachmentRowTarget(
        NpgsqlConnection Connection,
        NpgsqlTransaction? Transaction,
        CancellationToken CancellationToken);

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

    public async Task<Attachment> UpdateKeywordsAsync(
        int layerId,
        long featureId,
        long attachmentId,
        string? keywords,
        CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveTablesAsync(connection, null, false, cancellationToken).ConfigureAwait(false);
        var sql = $@"
            WITH updated AS (
                UPDATE {tables.Attachments}
                SET keywords = $4
                WHERE layer_id = $1 AND feature_id = $2 AND id = $3
                RETURNING id, feature_id, layer_id, filename, content_type, size, created_at, storage_path, keywords
            ), synced AS (
                UPDATE {NativeMetadataTable} m
                SET keywords = COALESCE(string_to_array(u.keywords, ','), ARRAY[]::text[])
                FROM updated u
                WHERE m.attachment_authority = $5 AND m.attachment_id = u.id
                    AND m.layer_id = u.layer_id AND m.feature_id = u.feature_id AND m.storage_path = u.storage_path
            )
            SELECT * FROM updated";

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(featureId);
        command.Parameters.AddWithValue(attachmentId);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, keywords ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(tables.Attachments);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new ResourceNotFoundException($"Attachment {attachmentId} not found for update");
        }

        return ReadAttachment(reader);
    }

    public async Task<Attachment> ReplaceAsync(
        int layerId,
        long featureId,
        long attachmentId,
        string filename,
        string contentType,
        Stream content,
        string? keywords = null,
        CancellationToken cancellationToken = default)
        => await ReplaceAsync(
            new AttachmentReplacementRequest
            {
                LayerId = layerId,
                FeatureId = featureId,
                AttachmentId = attachmentId,
                Filename = filename,
                ContentType = contentType,
                Content = content,
                Keywords = AttachmentKeywordChange.Set(keywords),
            },
            cancellationToken).ConfigureAwait(false);

    public async Task<Attachment> ReplaceAsync(
        AttachmentReplacementRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        var layerId = request.LayerId;
        var featureId = request.FeatureId;
        var attachmentId = request.AttachmentId;
        var existingAttachment = await GetAsync(layerId, featureId, attachmentId, cancellationToken).ConfigureAwait(false);
        if (!existingAttachment.HasValue)
        {
            throw new ResourceNotFoundException($"Attachment {attachmentId} not found for update");
        }

        var existing = existingAttachment.Value;
        var sanitizedFilename = SanitizeFileName(request.Filename);
        var folder = BuildAttachmentFolder(layerId, featureId);
        var sizeBytes = request.Content.CanSeek ? request.Content.Length : (long?)null;

        var uploadResult = await RequireFileStorage().UploadAsync(new FileUploadRequest
        {
            Content = request.Content,
            FileName = sanitizedFilename,
            ContentType = request.ContentType,
            SizeBytes = sizeBytes,
            Folder = folder
        }, cancellationToken).ConfigureAwait(false);

        if (!uploadResult.Success || uploadResult.File == null)
        {
            var message = uploadResult.ErrorMessage ?? "Attachment upload failed.";
            AttachmentLog.AttachmentUploadFailed(_logger, layerId, featureId, message);
            throw new InvalidOperationException(message);
        }

        var updatedAttachment = Attachment.Create(
            existing.Id,
            existing.FeatureId,
            existing.LayerId,
            sanitizedFilename,
            uploadResult.File.ContentType,
            uploadResult.File.SizeBytes,
            existing.CreatedAt,
            uploadResult.File.FileId,
            request.Keywords.ShouldUpdate ? request.Keywords.Value : existing.Keywords);

        Attachment updated;
        string previousStoragePath;
        var updateSpec = new AttachmentUpdateSpec
        {
            LayerId = layerId,
            FeatureId = featureId,
            Attachment = updatedAttachment,
            Keywords = request.Keywords,
        };
        try
        {
            (updated, previousStoragePath) = _attachmentLimits is null
                ? await UpdateAttachmentWithoutQuotaAsync(updateSpec, cancellationToken).ConfigureAwait(false)
                : await UpdateWithinQuotaAsync(updateSpec, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception updateException) when (updateException is not OutOfMemoryException)
        {
            await QueueFailedUploadCleanupAsync(new FailedUploadCleanup
            {
                StoragePath = uploadResult.File.FileId,
                LayerId = layerId,
                FeatureId = featureId,
                Operation = "replace metadata update failed",
                Failure = updateException
            }).ConfigureAwait(false);
            throw;
        }

        // Delete the superseded blob outside the update catch block so a timeout or cancellation
        // here cannot trigger compensating deletion of the newly committed object.
        if (!string.Equals(previousStoragePath, updated.StoragePath, StringComparison.Ordinal))
        {
            try
            {
                var deleted = await RequireFileStorage().DeleteAsync(previousStoragePath, cancellationToken).ConfigureAwait(false);
                if (!deleted)
                {
                    AttachmentLog.AttachmentFileMissing(_logger, previousStoragePath, layerId, featureId);
                }
            }
            catch (OperationCanceledException ex)
            {
                await RecordFailedBlobDeleteAsync(new FailedBlobDelete
                {
                    StoragePath = previousStoragePath,
                    LayerId = layerId,
                    FeatureId = featureId,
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
                    LayerId = layerId,
                    FeatureId = featureId,
                    Reason = ex.Message
                }).ConfigureAwait(false);
            }
        }

        return updated;
    }

    public async Task<bool> DeleteAsync(int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveTablesAsync(connection, null, false, cancellationToken).ConfigureAwait(false);
        var sql = $@"
            DELETE FROM {tables.Attachments}
            WHERE layer_id = $1 AND feature_id = $2 AND id = $3
            RETURNING storage_path";

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(featureId);
        command.Parameters.AddWithValue(attachmentId);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is not string storagePath)
        {
            return false;
        }

        try
        {
            var deleted = await RequireFileStorage().DeleteAsync(storagePath, cancellationToken);
            if (!deleted)
            {
                // ICloudFileStorage.DeleteAsync defines false as "file was not found". The row
                // is gone and so is the object, so the two stores agree and there is nothing to
                // reconcile — recording an orphan here would be a false positive.
                AttachmentLog.AttachmentFileMissing(_logger, storagePath, layerId, featureId);
            }
        }
        catch (OperationCanceledException ex)
        {
            await RecordFailedBlobDeleteAsync(new FailedBlobDelete
            {
                StoragePath = storagePath,
                LayerId = layerId,
                FeatureId = featureId,
                Reason = $"storage delete was canceled after the metadata row was committed away ({ex.GetType().Name})"
            }).ConfigureAwait(false);
            throw;
        }
        // codeql[cs/catch-of-all-exceptions]: any storage failure becomes a persisted retry and orphan record so the committed metadata delete is not rolled back
        catch (Exception ex)
        {
            AttachmentLog.AttachmentFileDeleteFailed(_logger, ex, storagePath);
            await RecordFailedBlobDeleteAsync(new FailedBlobDelete
            {
                StoragePath = storagePath,
                LayerId = layerId,
                FeatureId = featureId,
                Reason = ex.Message
            }).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<Attachment> UploadAsync(int layerId, long featureId, string filename, string contentType, Stream content, string? keywords = null, CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        // Sanitize filename to prevent path traversal attacks
        var sanitizedFilename = SanitizeFileName(filename);
        var folder = BuildAttachmentFolder(layerId, featureId);
        var sizeBytes = content.CanSeek ? content.Length : (long?)null;

        var uploadResult = await RequireFileStorage().UploadAsync(new FileUploadRequest
        {
            Content = content,
            FileName = sanitizedFilename,
            ContentType = contentType,
            SizeBytes = sizeBytes,
            Folder = folder
        }, cancellationToken);

        if (!uploadResult.Success || uploadResult.File == null)
        {
            var message = uploadResult.ErrorMessage ?? "Attachment upload failed.";
            AttachmentLog.AttachmentUploadFailed(_logger, layerId, featureId, message);
            throw new InvalidOperationException(message);
        }

        // Create attachment record
        var attachment = Attachment.CreateForUpload(
            id: 0, // Will be assigned by database
            featureId: featureId,
            layerId: layerId,
            filename: sanitizedFilename,
            contentType: uploadResult.File.ContentType,
            size: uploadResult.File.SizeBytes,
            storagePath: uploadResult.File.FileId,
            keywords: keywords);

        try
        {
            if (_attachmentLimits is null)
            {
                return await CreateAsync(layerId, featureId, attachment, cancellationToken).ConfigureAwait(false);
            }

            return await InsertWithinQuotaAsync(layerId, featureId, attachment, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception insertException) when (insertException is not OutOfMemoryException)
        {
            await QueueFailedUploadCleanupAsync(new FailedUploadCleanup
            {
                StoragePath = uploadResult.File.FileId,
                LayerId = layerId,
                FeatureId = featureId,
                Operation = "metadata insert failed",
                Failure = insertException
            }).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<AttachmentContent?> DownloadAsync(int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
    {
        var attachment = await GetAsync(layerId, featureId, attachmentId, cancellationToken);
        if (attachment == null)
        {
            return null;
        }

        var fileStream = await RequireFileStorage().DownloadAsync(attachment.Value.StoragePath, cancellationToken);
        if (fileStream == null)
        {
            return null;
        }

        return AttachmentContent.Create(attachment.Value, fileStream);
    }

    private static string SanitizeFileName(string filename) => UploadFileNameSanitizer.Sanitize(filename);

    private static string BuildAttachmentFolder(int layerId, long featureId)
    {
        return string.Join(
            '/',
            "attachments",
            layerId.ToString(CultureInfo.InvariantCulture),
            featureId.ToString(CultureInfo.InvariantCulture));
    }

    private async Task<Attachment> InsertWithinQuotaAsync(
        int layerId,
        long featureId,
        Attachment attachment,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EnforceUploadQuotaAsync(new AttachmentPublicationTransaction(connection, transaction, cancellationToken), attachment, null).ConfigureAwait(false);
        var created = await InsertAttachmentAsync(connection, transaction, layerId, featureId, attachment, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }

    private async Task<Attachment> InsertAttachmentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        int layerId,
        long featureId,
        Attachment attachment,
        CancellationToken cancellationToken)
    {
        var tables = await ResolveTablesAsync(connection, transaction, true, cancellationToken).ConfigureAwait(false);
        var sql = $@"
            INSERT INTO {tables.Attachments} (feature_id, layer_id, filename, content_type, size, created_at, storage_path, keywords, attachment_origin)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, 'honua')
            RETURNING id, feature_id, layer_id, filename, content_type, size, created_at, storage_path, keywords";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(featureId);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(attachment.Filename);
        command.Parameters.AddWithValue(attachment.ContentType);
        command.Parameters.AddWithValue(attachment.Size);
        command.Parameters.AddWithValue(attachment.CreatedAt);
        command.Parameters.AddWithValue(attachment.StoragePath);
        command.Parameters.AddWithValue(attachment.Keywords ?? (object)DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Failed to create attachment");
        }

        return ReadAttachment(reader);
    }

    internal static Attachment ReadAttachment(NpgsqlDataReader reader)
    {
        var id = reader.GetInt64(0); // id
        var featureId = reader.GetInt64(1); // feature_id
        var layerId = reader.GetInt32(2); // layer_id
        var filename = reader.GetString(3); // filename
        var contentType = reader.GetString(4); // content_type
        var size = reader.GetInt64(5); // size
        var createdAt = reader.GetDateTime(6); // created_at
        var storagePath = reader.GetString(7); // storage_path
        var keywords = reader.IsDBNull(8) ? null : reader.GetString(8); // keywords

        return Attachment.Create(id, featureId, layerId, filename, contentType, size, createdAt, storagePath, keywords);
    }
}
