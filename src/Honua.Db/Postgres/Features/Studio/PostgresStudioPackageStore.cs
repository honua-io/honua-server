// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Publishing;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Studio;

internal sealed partial class PostgresStudioPackageStore : IStudioPackageStore
{
    private const int MinListLimit = 1;
    private const int DefaultListLimit = 25;
    private const int MaxListLimit = 200;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _itemsTable;
    private readonly string _draftsTable;
    private readonly string _draftRevisionsTable;
    private readonly string _versionsTable;
    private readonly string _checkpointVersionsTable;
    private readonly string _dependenciesTable;
    private readonly string _publicationRequestsTable;
    private readonly string _rollbackRequestsTable;
    private readonly string? _promotionSchema;

    public PostgresStudioPackageStore(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        _connectionProvider = connectionProvider;
        _itemsTable = SchemaSearchPath.QualifyTable("studio_content_items", schemaName);
        _draftsTable = SchemaSearchPath.QualifyTable("studio_package_drafts", schemaName);
        _draftRevisionsTable = SchemaSearchPath.QualifyTable("studio_draft_revisions", schemaName);
        _versionsTable = SchemaSearchPath.QualifyTable("studio_content_versions", schemaName);
        _checkpointVersionsTable = SchemaSearchPath.QualifyTable("saved_map_checkpoint_versions", schemaName);
        _dependenciesTable = SchemaSearchPath.QualifyTable("studio_content_version_dependencies", schemaName);
        _publicationRequestsTable = SchemaSearchPath.QualifyTable("studio_publication_requests", schemaName);
        _rollbackRequestsTable = SchemaSearchPath.QualifyTable("studio_rollback_requests", schemaName);
        _promotionSchema = schemaName;
    }

    public StudioPackagePersistenceMode PersistenceMode => StudioPackagePersistenceMode.Durable;

    public async Task<StudioPackageDraft> CreateDraftAsync(
        StudioPackageDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var envelopeJson = SerializeEnvelope(draft.Envelope);
        var validationJson = SerializeValidation(draft.Validation);
        var family = ToDbFamily(draft.Family);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        try
        {
            await UpsertItemAsync(
                connection,
                transaction,
                draft.ItemId,
                draft.PackageKey,
                draft.WorkspaceId,
                draft.Family,
                currentVersionId: null,
                publishedVersionId: null,
                draft.OwnerId,
                draft.TenantId,
                draft.CreatedBy,
                draft.UpdatedBy,
                draft.CreatedAt,
                draft.UpdatedAt,
                cancellationToken,
                draft.ExpectedExistingItemOwnerId,
                draft.ExpectedExistingItemPresent,
                enforceCreationOwnerFence: true).ConfigureAwait(false);

            var sql = $"""
                INSERT INTO {_draftsTable}
                    (draft_id, item_id, package_key, workspace_id, owner_id, tenant_id, family,
                     envelope, validation, base_version_id, generation,
                     created_by, updated_by, created_at, updated_at)
                VALUES
                    (@draft_id, @item_id, @package_key, @workspace_id, @owner_id, @tenant_id, @family,
                     @envelope, @validation, @base_version_id, @generation,
                     @created_by, @updated_by, @created_at, @updated_at)
                """;
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("@draft_id", draft.DraftId);
            command.Parameters.AddWithValue("@item_id", draft.ItemId);
            command.Parameters.AddWithValue("@package_key", draft.PackageKey);
            command.Parameters.AddWithValue("@workspace_id", (object?)draft.WorkspaceId ?? DBNull.Value);
            command.Parameters.AddWithValue("@owner_id", (object?)draft.OwnerId ?? DBNull.Value);
            command.Parameters.AddWithValue("@tenant_id", (object?)draft.TenantId ?? DBNull.Value);
            command.Parameters.AddWithValue("@family", family);
            command.Parameters.Add(new NpgsqlParameter("@envelope", NpgsqlDbType.Jsonb) { Value = envelopeJson });
            command.Parameters.Add(new NpgsqlParameter("@validation", NpgsqlDbType.Jsonb) { Value = validationJson });
            command.Parameters.AddWithValue("@base_version_id", (object?)draft.BaseVersionId ?? DBNull.Value);
            command.Parameters.AddWithValue("@generation", draft.Generation);
            command.Parameters.AddWithValue("@created_by", (object?)draft.CreatedBy ?? DBNull.Value);
            command.Parameters.AddWithValue("@updated_by", (object?)draft.UpdatedBy ?? DBNull.Value);
            command.Parameters.AddWithValue("@created_at", draft.CreatedAt);
            command.Parameters.AddWithValue("@updated_at", draft.UpdatedAt);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return draft;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Studio package key conflicts with an existing content item.", ex);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<StudioPackageDraft?> GetDraftAsync(
        Guid draftId,
        CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT draft_id, item_id, package_key, workspace_id, owner_id, family,
                   envelope, validation, base_version_id, generation,
                   created_by, updated_by, created_at, updated_at, tenant_id
            FROM {_draftsTable}
            WHERE draft_id = @draft_id
            """;

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@draft_id", draftId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadDraft(reader)
            : null;
    }

    public async Task<StudioPackageDraft?> UpdateDraftAsync(
        StudioPackageDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var envelopeJson = SerializeEnvelope(draft.Envelope);
        var validationJson = SerializeValidation(draft.Validation);
        var sql = $"""
            UPDATE {_draftsTable}
            SET package_key = @package_key,
                workspace_id = @workspace_id,
                owner_id = @owner_id,
                family = @family,
                envelope = @envelope,
                validation = @validation,
                generation = generation + 1,
                updated_by = @updated_by,
                updated_at = @updated_at
            WHERE draft_id = @draft_id
              AND item_id = @item_id
              AND generation = @generation
            RETURNING draft_id, item_id, package_key, workspace_id, owner_id, family,
                      envelope, validation, base_version_id, generation,
                      created_by, updated_by, created_at, updated_at, tenant_id
            """;

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await lease.Connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var committed = false;
        try
        {
            await using var command = new NpgsqlCommand(sql, lease.Connection, transaction);
            command.Parameters.AddWithValue("@draft_id", draft.DraftId);
            command.Parameters.AddWithValue("@item_id", draft.ItemId);
            command.Parameters.AddWithValue("@package_key", draft.PackageKey);
            command.Parameters.AddWithValue("@workspace_id", (object?)draft.WorkspaceId ?? DBNull.Value);
            command.Parameters.AddWithValue("@owner_id", (object?)draft.OwnerId ?? DBNull.Value);
            command.Parameters.AddWithValue("@family", ToDbFamily(draft.Family));
            command.Parameters.Add(new NpgsqlParameter("@envelope", NpgsqlDbType.Jsonb) { Value = envelopeJson });
            command.Parameters.Add(new NpgsqlParameter("@validation", NpgsqlDbType.Jsonb) { Value = validationJson });
            command.Parameters.AddWithValue("@updated_by", (object?)draft.UpdatedBy ?? DBNull.Value);
            command.Parameters.AddWithValue("@updated_at", draft.UpdatedAt);
            command.Parameters.AddWithValue("@generation", draft.Generation);

            StudioPackageDraft updated;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                    var state = await GetDraftStateAsync(
                        lease.Connection,
                        transaction,
                        draft.DraftId,
                        lockRow: false,
                        cancellationToken).ConfigureAwait(false);
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    committed = true;
                    if (state is null)
                    {
                        return null;
                    }

                    if (state.Value.ItemId != draft.ItemId)
                    {
                        throw new KeyNotFoundException("Studio package draft was not found.");
                    }

                    throw new InvalidOperationException("Stale draft generation; refresh and retry.");
                }

                updated = ReadDraft(reader);
            }

            await UpsertItemAsync(
                lease.Connection,
                transaction,
                updated.ItemId,
                updated.PackageKey,
                updated.WorkspaceId,
                updated.Family,
                currentVersionId: null,
                publishedVersionId: null,
                updated.OwnerId,
                updated.TenantId,
                updated.CreatedBy,
                updated.UpdatedBy,
                updated.CreatedAt,
                updated.UpdatedAt,
                cancellationToken).ConfigureAwait(false);

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return updated;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            if (!committed)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            throw new InvalidOperationException("Studio package key conflicts with an existing content item.", ex);
        }
        catch
        {
            if (!committed)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            throw;
        }
    }

    public Task<bool> DeleteDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
        => DeleteDraftCoreAsync(draftId, null, cancellationToken);

    public Task<bool> DeleteDraftAsync(Guid draftId, long expectedGeneration, CancellationToken cancellationToken = default)
        => DeleteDraftCoreAsync(draftId, expectedGeneration, cancellationToken);

    public async Task<bool> DeleteContentItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        try
        {
            var target = await LockContentItemForDeletionAsync(transaction, itemId, cancellationToken).ConfigureAwait(false);
            if (target is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            var references = await FindReferencingContentItemsAsync(
                transaction, target.Value, cancellationToken).ConfigureAwait(false);
            if (references.Count > 0)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw new StudioContentItemInUseException(references);
            }

            await using (var deleteCommand = new NpgsqlCommand(
                $"DELETE FROM {_itemsTable} WHERE item_id = @item_id", connection, transaction))
            {
                deleteCommand.Parameters.AddWithValue("@item_id", itemId);
                var deleted = await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (deleted == 0)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }
            }

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            throw;
        }
    }

    private readonly record struct StudioItemDeletionTarget(Guid ItemId, string PackageKey);

    private async Task<StudioItemDeletionTarget?> LockContentItemForDeletionAsync(
        NpgsqlTransaction transaction,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT package_key FROM {_itemsTable} WHERE item_id = @item_id FOR UPDATE",
            transaction.Connection!,
            transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        var packageKey = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return packageKey is null ? null : new StudioItemDeletionTarget(itemId, packageKey);
    }

    private async Task<List<StudioContentItemReference>> FindReferencingContentItemsAsync(
        NpgsqlTransaction transaction,
        StudioItemDeletionTarget target,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH active_refs AS (
                SELECT i.item_id, i.family, i.package_key, d.dependency_ref AS ref_value
                FROM {_itemsTable} AS i
                JOIN {_dependenciesTable} AS d
                  ON d.item_id = i.item_id
                 AND (d.version_id = i.current_version_id OR d.version_id = i.published_version_id)
                WHERE i.item_id <> @item_id
                UNION ALL
                SELECT dr.item_id, dr.family, dr.package_key, dep ->> 'ref' AS ref_value
                FROM {_draftsTable} AS dr
                CROSS JOIN LATERAL jsonb_array_elements(COALESCE(dr.envelope -> 'dependencies', '[]'::jsonb)) AS dep
                WHERE dr.item_id <> @item_id
            )
            SELECT DISTINCT item_id, family, package_key
            FROM active_refs
            WHERE ref_value = @item_id_text OR ref_value = @package_key
            ORDER BY package_key, item_id
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection!, transaction);
        command.Parameters.AddWithValue("@item_id", target.ItemId);
        command.Parameters.AddWithValue("@item_id_text", target.ItemId.ToString("D"));
        command.Parameters.AddWithValue("@package_key", target.PackageKey);
        var results = new List<StudioContentItemReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new StudioContentItemReference(
                reader.GetString(1),
                reader.GetGuid(0),
                reader.GetString(2)));
        }

        return results;
    }

    private async Task<bool> DeleteDraftCoreAsync(Guid draftId, long? expectedGeneration, CancellationToken cancellationToken)
    {
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        try
        {
            var generationPredicate = expectedGeneration.HasValue ? " AND generation = @generation" : string.Empty;
            var deleteDraftSql = $"DELETE FROM {_draftsTable} WHERE draft_id = @draft_id{generationPredicate} RETURNING item_id";
            Guid? itemId = null;
            await using (var command = new NpgsqlCommand(deleteDraftSql, connection, transaction))
            {
                command.Parameters.AddWithValue("@draft_id", draftId);
                if (expectedGeneration.HasValue)
                {
                    command.Parameters.AddWithValue("@generation", expectedGeneration.Value);
                }
                var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (result is Guid deletedItemId)
                {
                    itemId = deletedItemId;
                }
            }

            if (itemId is null)
            {
                var state = expectedGeneration.HasValue
                    ? await GetDraftStateAsync(connection, transaction, draftId, lockRow: false, cancellationToken).ConfigureAwait(false)
                    : null;
                if (state is not null)
                {
                    throw new InvalidOperationException("Stale draft generation; refresh and retry.");
                }
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await DeleteOrphanItemAsync(transaction, itemId.Value, cancellationToken).ConfigureAwait(false);

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async Task DeleteOrphanItemAsync(NpgsqlTransaction transaction, Guid itemId, CancellationToken cancellationToken)
    {
        var cascadeSql = $"""
            DELETE FROM {_itemsTable}
            WHERE item_id = @item_id
              AND current_version_id IS NULL
              AND published_version_id IS NULL
              AND NOT EXISTS (SELECT 1 FROM {_draftsTable} WHERE item_id = @item_id)
            """;
        await using (var cascadeCommand = new NpgsqlCommand(cascadeSql, transaction.Connection, transaction))
        {
            cascadeCommand.Parameters.AddWithValue("@item_id", itemId);
            await cascadeCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<StudioContentVersion> CreateVersionAsync(
        StudioPackageDraft draft,
        string? changeNote,
        string? actorId,
        CancellationToken cancellationToken = default) =>
        CreateVersionCoreAsync(draft, changeNote, actorId, checkpoint: null, cancellationToken);

    public async Task AdvanceDraftBaseVersionAsync(Guid draftId, Guid versionId, CancellationToken cancellationToken = default)
    {
        var sql = $"UPDATE {_draftsTable} SET base_version_id = @version_id WHERE draft_id = @draft_id";
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@draft_id", draftId);
        command.Parameters.AddWithValue("@version_id", versionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<StudioContentVersion> CreateCheckpointVersionAsync(
        StudioPackageDraft draft,
        string? changeNote,
        string? actorId,
        StudioVersionCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return CreateVersionCoreAsync(draft, changeNote, actorId, checkpoint, cancellationToken);
    }

    private async Task<StudioContentVersion> CreateVersionCoreAsync(
        StudioPackageDraft draft,
        string? changeNote,
        string? actorId,
        StudioVersionCheckpoint? checkpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var createdAt = DateTimeOffset.UtcNow;
        var envelopeJson = SerializeEnvelope(draft.Envelope);
        var validationJson = SerializeValidation(draft.Validation);
        var dependencies = draft.Envelope.Dependencies ?? Array.Empty<StudioPackageDependency>();
        var provenance = draft.Envelope.Provenance ?? Array.Empty<StudioProvenanceRef>();
        var dependenciesJson = JsonSerializer.Serialize(
            dependencies.ToArray(),
            StudioJsonContext.Default.StudioPackageDependencyArray);
        var provenanceJson = JsonSerializer.Serialize(
            provenance.ToArray(),
            StudioJsonContext.Default.StudioProvenanceRefArray);
        // The exact bytes hashed are persisted beside the digest. The envelope
        // column is jsonb, which reorders object keys, so the input cannot be re-derived on read.
        var contentHashInput = StudioPackageHash.ComputeInput(draft.Envelope);
        var contentHash = StudioPackageHash.ComputeFromInput(contentHashInput);
        var versionId = Guid.NewGuid();

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var committed = false;
        try
        {
            var draftState = await GetDraftStateAsync(
                connection,
                transaction,
                draft.DraftId,
                lockRow: true,
                cancellationToken).ConfigureAwait(false);
            if (draftState is null)
            {
                throw new KeyNotFoundException("Studio package draft was not found.");
            }

            if (draftState.Value.ItemId != draft.ItemId)
            {
                throw new KeyNotFoundException("Studio package draft was not found.");
            }

            if (draftState.Value.Generation != draft.Generation)
            {
                throw new InvalidOperationException("Stale draft generation; refresh and retry.");
            }

            await UpsertItemAsync(
                connection,
                transaction,
                draft.ItemId,
                draft.PackageKey,
                draft.WorkspaceId,
                draft.Family,
                currentVersionId: null,
                publishedVersionId: null,
                draft.OwnerId,
                draft.TenantId,
                draft.CreatedBy,
                actorId,
                draft.CreatedAt,
                createdAt,
                cancellationToken).ConfigureAwait(false);

            await LockItemAsync(connection, transaction, draft.ItemId, cancellationToken).ConfigureAwait(false);
            var versionWrite = new StudioVersionWrite(connection, transaction);
            if (checkpoint is null)
            {
                await EnsureDraftBuildsOnCurrentVersionAsync(versionWrite, draft, cancellationToken).ConfigureAwait(false);
            }

            var versionNumber = await NextVersionNumberAsync(connection, transaction, draft.ItemId, cancellationToken).ConfigureAwait(false);
            var insertSql = $"""
                INSERT INTO {_versionsTable}
                    (version_id, item_id, package_key, workspace_id, owner_id, tenant_id, version_number, content_hash,
                     content_hash_input, envelope, validation, dependencies, provenance,
                     source_draft_id, base_version_id, change_note, created_by, created_at)
                VALUES
                    (@version_id, @item_id, @package_key, @workspace_id, @owner_id, @tenant_id, @version_number, @content_hash,
                     @content_hash_input, @envelope, @validation, @dependencies, @provenance,
                     @source_draft_id, @base_version_id, @change_note, @created_by, @created_at)
                """;
            await using (var command = new NpgsqlCommand(insertSql, connection, transaction))
            {
                command.Parameters.AddWithValue("@version_id", versionId);
                command.Parameters.AddWithValue("@item_id", draft.ItemId);
                command.Parameters.AddWithValue("@package_key", draft.PackageKey);
                command.Parameters.AddWithValue("@workspace_id", (object?)draft.WorkspaceId ?? DBNull.Value);
                command.Parameters.AddWithValue("@owner_id", (object?)draft.OwnerId ?? DBNull.Value);
                command.Parameters.AddWithValue("@tenant_id", (object?)draft.TenantId ?? DBNull.Value);
                command.Parameters.AddWithValue("@version_number", versionNumber);
                command.Parameters.AddWithValue("@content_hash", contentHash);
                command.Parameters.Add(new NpgsqlParameter("@content_hash_input", NpgsqlDbType.Bytea) { Value = contentHashInput });
                command.Parameters.Add(new NpgsqlParameter("@envelope", NpgsqlDbType.Jsonb) { Value = envelopeJson });
                command.Parameters.Add(new NpgsqlParameter("@validation", NpgsqlDbType.Jsonb) { Value = validationJson });
                command.Parameters.Add(new NpgsqlParameter("@dependencies", NpgsqlDbType.Jsonb) { Value = dependenciesJson });
                command.Parameters.Add(new NpgsqlParameter("@provenance", NpgsqlDbType.Jsonb) { Value = provenanceJson });
                command.Parameters.AddWithValue("@source_draft_id", draft.DraftId);
                command.Parameters.AddWithValue("@base_version_id", (object?)draft.BaseVersionId ?? DBNull.Value);
                command.Parameters.AddWithValue("@change_note", (object?)changeNote ?? DBNull.Value);
                command.Parameters.AddWithValue("@created_by", (object?)actorId ?? DBNull.Value);
                command.Parameters.AddWithValue("@created_at", createdAt);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await InsertDependencySidecarsAsync(connection, transaction, draft.ItemId, versionId, dependencies, cancellationToken).ConfigureAwait(false);
            if (checkpoint is not null)
            {
                await InsertCheckpointVersionAsync(
                        connection,
                        transaction,
                        versionId,
                        checkpoint,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            await UpdatePointersAsync(
                connection,
                transaction,
                draft.ItemId,
                currentVersionId: versionId,
                publishedVersionId: null,
                actorId,
                createdAt,
                updateCurrent: true,
                updatePublished: false,
                expectedCurrentVersionId: null,
                cancellationToken).ConfigureAwait(false);
            await AdvanceDraftBaseVersionAsync(versionWrite, new DraftVersionLink(draft.DraftId, versionId), cancellationToken)
                .ConfigureAwait(false);

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            committed = true;
            return (await GetVersionAsync(draft.ItemId, versionId, cancellationToken).ConfigureAwait(false))!;
        }
        catch
        {
            if (!committed)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            throw;
        }
    }

    public async Task<IReadOnlyList<StudioContentVersion>> ListVersionsAsync(
        Guid itemId,
        CancellationToken cancellationToken = default)
    {
        var sql = VersionSelectSql(_versionsTable) + " WHERE item_id = @item_id ORDER BY version_number";
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@item_id", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var versions = new List<StudioContentVersion>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            versions.Add(ReadVersion(reader));
        }

        return versions;
    }

    public async Task<StudioContentVersion?> GetVersionAsync(
        Guid itemId,
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        var sql = VersionSelectSql(_versionsTable, includeHashInput: true) + " WHERE item_id = @item_id AND version_id = @version_id";
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@item_id", itemId);
        command.Parameters.AddWithValue("@version_id", versionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadVersion(reader, includeHashInput: true)
            : null;
    }

    public async Task<StudioCheckpointedVersion?> GetLatestCheckpointVersionAsync(
        string mapId,
        long afterCursor,
        long throughCursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mapId);
        if (afterCursor < 0 || throughCursor < afterCursor)
        {
            throw new ArgumentOutOfRangeException(
                nameof(afterCursor),
                "Checkpoint cursor bounds must be non-negative and ordered.");
        }

        var sql = $"""
            SELECT v.version_id, v.item_id, v.package_key, v.workspace_id, v.owner_id,
                   v.version_number, v.content_hash, v.envelope, v.validation, v.dependencies,
                   v.provenance, v.source_draft_id, v.base_version_id, v.change_note,
                   v.created_by, v.created_at, v.tenant_id, c.map_id, c.checkpoint_cursor
            FROM {_checkpointVersionsTable} AS c
            INNER JOIN {_versionsTable} AS v ON v.version_id = c.version_id
            WHERE c.map_id = @map_id
              AND c.acknowledged_at IS NULL
              AND c.checkpoint_cursor >= @after_cursor
              AND c.checkpoint_cursor <= @through_cursor
            ORDER BY c.checkpoint_cursor DESC, c.created_at DESC, v.version_number DESC
            LIMIT 1
            """;
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@map_id", mapId);
        command.Parameters.AddWithValue("@after_cursor", afterCursor);
        command.Parameters.AddWithValue("@through_cursor", throughCursor);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new StudioCheckpointedVersion
        {
            Version = ReadVersion(reader),
            Checkpoint = new StudioVersionCheckpoint
            {
                MapId = reader.GetString(17),
                OperationCursor = reader.GetInt64(18),
            },
        };
    }

    public async Task AcknowledgeCheckpointVersionAsync(
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        var sql = $"""
            UPDATE {_checkpointVersionsTable}
            SET acknowledged_at = COALESCE(acknowledged_at, @acknowledged_at)
            WHERE version_id = @version_id
            """;
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@acknowledged_at", DateTimeOffset.UtcNow);
        command.Parameters.AddWithValue("@version_id", versionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<StudioContentItemPointers?> GetPointersAsync(
        Guid itemId,
        CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT item_id, current_version_id, published_version_id, owner_id, tenant_id
            FROM {_itemsTable}
            WHERE item_id = @item_id
            """;
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@item_id", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadPointers(reader)
            : null;
    }

    public async Task<StudioContentItemListResult> ListContentItemsAsync(
        StudioContentItemQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = ClampLimit(query.Limit);
        var filter = BuildContentItemFilter(query);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;

        var total = await CountAsync(connection, _itemsTable, filter, cancellationToken).ConfigureAwait(false);

        var sql = new StringBuilder();
        sql.Append("SELECT item_id, package_key, workspace_id, family, current_version_id, published_version_id, owner_id, ");
        sql.Append("created_by, updated_by, created_at, updated_at FROM ").Append(_itemsTable).Append(' ').Append(filter.Sql);

        await using var command = new NpgsqlCommand { Connection = connection };
        ApplyFilterParameters(command, filter.Parameters);

        var hasWhere = filter.Sql.Length > 0;
        if (StudioListCursor.TryDecode(query.Cursor, out var cursorUpdatedAt, out var cursorId))
        {
            sql.Append(hasWhere ? " AND " : " WHERE ");
            sql.Append("(updated_at, item_id) < (@cursor_updated_at, @cursor_item_id)");
            command.Parameters.Add(new NpgsqlParameter("@cursor_updated_at", NpgsqlDbType.TimestampTz) { Value = cursorUpdatedAt });
            command.Parameters.Add(new NpgsqlParameter("@cursor_item_id", NpgsqlDbType.Uuid) { Value = cursorId });
        }

        sql.Append(" ORDER BY updated_at DESC, item_id DESC LIMIT @limit");
        command.Parameters.Add(new NpgsqlParameter("@limit", NpgsqlDbType.Integer) { Value = limit + 1 });
        command.CommandText = sql.ToString();

        var rows = new List<StudioContentItemSummary>(limit);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(ReadContentItemSummary(reader));
            }
        }

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            var lastKept = rows[limit - 1];
            rows.RemoveAt(rows.Count - 1);
            nextCursor = StudioListCursor.Encode(lastKept.UpdatedAt, lastKept.ItemId);
        }

        return new StudioContentItemListResult { Items = rows, Total = total, NextCursor = nextCursor };
    }

    public async Task<StudioPackageDraftListResult> ListDraftsAsync(
        StudioPackageDraftQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = ClampLimit(query.Limit);
        var filter = BuildDraftFilter(query);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;

        var total = await CountAsync(connection, _draftsTable, filter, cancellationToken).ConfigureAwait(false);

        var sql = new StringBuilder();
        sql.Append("""
            SELECT draft_id, item_id, package_key, workspace_id, owner_id, family,
                   envelope, validation, base_version_id, generation,
                   created_by, updated_by, created_at, updated_at, tenant_id
            FROM
            """);
        sql.Append(' ').Append(_draftsTable).Append(' ').Append(filter.Sql);

        await using var command = new NpgsqlCommand { Connection = connection };
        ApplyFilterParameters(command, filter.Parameters);

        var hasWhere = filter.Sql.Length > 0;
        if (StudioListCursor.TryDecode(query.Cursor, out var cursorUpdatedAt, out var cursorId))
        {
            sql.Append(hasWhere ? " AND " : " WHERE ");
            sql.Append("(updated_at, draft_id) < (@cursor_updated_at, @cursor_draft_id)");
            command.Parameters.Add(new NpgsqlParameter("@cursor_updated_at", NpgsqlDbType.TimestampTz) { Value = cursorUpdatedAt });
            command.Parameters.Add(new NpgsqlParameter("@cursor_draft_id", NpgsqlDbType.Uuid) { Value = cursorId });
        }

        sql.Append(" ORDER BY updated_at DESC, draft_id DESC LIMIT @limit");
        command.Parameters.Add(new NpgsqlParameter("@limit", NpgsqlDbType.Integer) { Value = limit + 1 });
        command.CommandText = sql.ToString();

        var rows = new List<StudioPackageDraft>(limit);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(ReadDraft(reader));
            }
        }

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            var lastKept = rows[limit - 1];
            rows.RemoveAt(rows.Count - 1);
            nextCursor = StudioListCursor.Encode(lastKept.UpdatedAt, lastKept.DraftId);
        }

        return new StudioPackageDraftListResult { Items = rows, Total = total, NextCursor = nextCursor };
    }

    private static int ClampLimit(int requested)
    {
        if (requested <= 0)
        {
            return DefaultListLimit;
        }

        return Math.Min(MaxListLimit, Math.Max(MinListLimit, requested));
    }

    private static async Task<int> CountAsync(
        NpgsqlConnection connection,
        string table,
        SqlFilter filter,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM {table} {filter.Sql}", connection);
        ApplyFilterParameters(command, filter.Parameters);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? (int)Math.Clamp(count, 0, int.MaxValue) : 0;
    }

    private static void ApplyFilterParameters(
        NpgsqlCommand command,
        IReadOnlyList<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        foreach (var (name, type, value) in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value });
        }
    }

    private static SqlFilter BuildContentItemFilter(StudioContentItemQuery query)
    {
        var clauses = new List<string>();
        var parameters = new List<(string, NpgsqlDbType, object)>();

        if (query.Families is { Count: > 0 } families)
        {
            clauses.Add("family = ANY(@families)");
            parameters.Add(("@families", NpgsqlDbType.Array | NpgsqlDbType.Text, families.Select(ToDbFamily).ToArray()));
        }

        if (!string.IsNullOrWhiteSpace(query.WorkspaceId))
        {
            clauses.Add("workspace_id = @workspace_id");
            parameters.Add(("@workspace_id", NpgsqlDbType.Text, query.WorkspaceId));
        }

        if (!string.IsNullOrWhiteSpace(query.OwnerId))
        {
            clauses.Add("owner_id = @owner_id");
            parameters.Add(("@owner_id", NpgsqlDbType.Text, query.OwnerId));
        }

        if (!string.IsNullOrWhiteSpace(query.SearchTerm))
        {
            clauses.Add("package_key ILIKE @search_term");
            parameters.Add(("@search_term", NpgsqlDbType.Text, $"%{PostgresLikeLiteral.Escape(query.SearchTerm.Trim())}%"));
        }

        if (query.States is { Count: > 0 } states)
        {
            var stateClauses = states.Select(StateSqlPredicate).ToArray();
            clauses.Add("(" + string.Join(" OR ", stateClauses) + ")");
        }

        AppendTenantClause(query.Tenant, clauses, parameters);

        return new SqlFilter(clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses), parameters);
    }

    private static SqlFilter BuildDraftFilter(StudioPackageDraftQuery query)
    {
        var clauses = new List<string>();
        var parameters = new List<(string, NpgsqlDbType, object)>();

        if (query.Families is { Count: > 0 } families)
        {
            clauses.Add("family = ANY(@families)");
            parameters.Add(("@families", NpgsqlDbType.Array | NpgsqlDbType.Text, families.Select(ToDbFamily).ToArray()));
        }

        if (!string.IsNullOrWhiteSpace(query.WorkspaceId))
        {
            clauses.Add("workspace_id = @workspace_id");
            parameters.Add(("@workspace_id", NpgsqlDbType.Text, query.WorkspaceId));
        }

        if (!string.IsNullOrWhiteSpace(query.OwnerId))
        {
            clauses.Add("owner_id = @owner_id");
            parameters.Add(("@owner_id", NpgsqlDbType.Text, query.OwnerId));
        }

        if (!string.IsNullOrWhiteSpace(query.SearchTerm))
        {
            clauses.Add("package_key ILIKE @search_term");
            parameters.Add(("@search_term", NpgsqlDbType.Text, $"%{PostgresLikeLiteral.Escape(query.SearchTerm.Trim())}%"));
        }

        AppendTenantClause(query.Tenant, clauses, parameters);

        return new SqlFilter(clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses), parameters);
    }

    private static void AppendTenantClause(
        TenantScopeFilter? tenant,
        List<string> clauses,
        List<(string, NpgsqlDbType, object)> parameters)
    {
        if (tenant is null)
        {
            return;
        }

        if (tenant.TenantId is null)
        {
            clauses.Add(tenant.IncludeUnassigned
                ? "tenant_id IS NULL"
                : "FALSE");
            return;
        }

        clauses.Add(tenant.IncludeUnassigned
            ? "(tenant_id = @tenant_id OR tenant_id IS NULL)"
            : "tenant_id = @tenant_id");
        parameters.Add(("@tenant_id", NpgsqlDbType.Text, tenant.TenantId));
    }

    private static string StateSqlPredicate(StudioContentItemState state) => state switch
    {
        StudioContentItemState.Draft => "current_version_id IS NULL",
        StudioContentItemState.Current => "current_version_id IS NOT NULL AND published_version_id IS NULL",
        StudioContentItemState.Published => "published_version_id IS NOT NULL",
        _ => "FALSE",
    };

    private static StudioContentItemSummary ReadContentItemSummary(NpgsqlDataReader reader)
    {
        var currentVersionId = reader.IsDBNull(4) ? (Guid?)null : reader.GetGuid(4);
        var publishedVersionId = reader.IsDBNull(5) ? (Guid?)null : reader.GetGuid(5);
        return new StudioContentItemSummary
        {
            ItemId = reader.GetGuid(0),
            PackageKey = reader.GetString(1),
            WorkspaceId = reader.IsDBNull(2) ? null : reader.GetString(2),
            Family = FromDbFamily(reader.GetString(3)),
            State = publishedVersionId is not null
                ? StudioContentItemState.Published
                : currentVersionId is not null
                    ? StudioContentItemState.Current
                    : StudioContentItemState.Draft,
            CurrentVersionId = currentVersionId,
            PublishedVersionId = publishedVersionId,
            OwnerId = reader.IsDBNull(6) ? null : reader.GetString(6),
            CreatedBy = reader.IsDBNull(7) ? null : reader.GetString(7),
            UpdatedBy = reader.IsDBNull(8) ? null : reader.GetString(8),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(9),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(10),
        };
    }

    private readonly record struct SqlFilter(string Sql, IReadOnlyList<(string Name, NpgsqlDbType Type, object Value)> Parameters);

    public async Task<StudioPublicationRequest> CreatePublicationRequestAsync(
        StudioPublicationRequest request,
        Guid? expectedCurrentVersionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        try
        {
            var (existing, payloadMatches) = await GetPublicationRequestForReplayAsync(
                connection, transaction, request, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!PublicationRequestMatches(existing, request, payloadMatches))
                {
                    throw new InvalidOperationException("The Studio publication request ID is already bound to different content.");
                }

                await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
                return existing;
            }

            var version = await GetVersionForPublicationAsync(
                connection, transaction, request.ItemId, request.VersionId, cancellationToken).ConfigureAwait(false);
            if (version is null)
            {
                throw new KeyNotFoundException("Studio content version was not found.");
            }

            var item = await GetPointersAsync(
                connection, transaction, request.ItemId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Studio content item was not found.");
            var deployment = CreateHostedDeployment(version, item, request);
            request = request with { DeploymentId = deployment?.DeploymentId };
            var intentJson = request.Intent is null
                ? null
                : JsonSerializer.Serialize(request.Intent, StudioJsonContext.Default.StudioPublicationIntent);
            var validationJson = SerializeValidation(request.Validation);
            var status = ToDbPublicationStatus(request.Status);

            await EnsurePublicationRouteAvailableAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);

            var insertSql = $"""
                INSERT INTO {_publicationRequestsTable}
                    (request_id, item_id, version_id, intent, status, validation,
                     warning_acknowledgement, requested_by, created_at, deployment_id,
                     governs_studio_routes)
                VALUES
                    (@request_id, @item_id, @version_id, @intent, @status, @validation,
                     @warning_acknowledgement, @requested_by, @created_at, @deployment_id,
                     @governs_studio_routes)
                """;
            await using (var command = new NpgsqlCommand(insertSql, connection, transaction))
            {
                command.Parameters.AddWithValue("@request_id", request.RequestId);
                command.Parameters.AddWithValue("@item_id", request.ItemId);
                command.Parameters.AddWithValue("@version_id", request.VersionId);
                command.Parameters.Add(new NpgsqlParameter("@intent", NpgsqlDbType.Jsonb) { Value = (object?)intentJson ?? DBNull.Value });
                command.Parameters.AddWithValue("@status", status);
                command.Parameters.Add(new NpgsqlParameter("@validation", NpgsqlDbType.Jsonb) { Value = validationJson });
                command.Parameters.AddWithValue("@warning_acknowledgement", (object?)request.WarningAcknowledgement ?? DBNull.Value);
                command.Parameters.AddWithValue("@requested_by", (object?)request.RequestedBy ?? DBNull.Value);
                command.Parameters.AddWithValue("@created_at", request.CreatedAt);
                command.Parameters.AddWithValue("@deployment_id", (object?)request.DeploymentId ?? DBNull.Value);
                command.Parameters.AddWithValue("@governs_studio_routes", request.GovernsStudioRoutes);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (request.Status == StudioPublicationRequestStatus.Accepted)
            {
                // The published-pointer move carries the approval's
                // expected current_version_id as a SQL predicate, evaluated in the same
                // transaction as the request insert. Under Read Committed the UPDATE row lock
                // makes this a genuine compare-and-set: a draft saved after the proposal was
                // validated commits a new current_version_id, the predicate then matches zero
                // rows, and the whole request rolls back as a typed conflict instead of
                // publishing a version the reviewer never approved as current.
                await UpdatePointersAsync(
                    connection,
                    transaction,
                    request.ItemId,
                    currentVersionId: null,
                    publishedVersionId: request.VersionId,
                    request.RequestedBy,
                    request.CreatedAt,
                    updateCurrent: false,
                    updatePublished: true,
                    expectedCurrentVersionId,
                    cancellationToken,
                    governingPublicationRequestId: request.RequestId).ConfigureAwait(false);

                if (deployment is not null)
                {
                    await PersistHostedDeploymentAsync(
                        connection, transaction, deployment, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await RetireHostedDeploymentForItemAsync(
                        connection, transaction, item, request, cancellationToken).ConfigureAwait(false);
                }
            }

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return request;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async Task EnsurePublicationRouteAvailableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StudioPublicationRequest request,
        CancellationToken cancellationToken)
    {
        var route = request.Intent?.Route;
        if (request.Status != StudioPublicationRequestStatus.Accepted
            || !request.GovernsStudioRoutes
            || string.IsNullOrWhiteSpace(route))
        {
            return;
        }

        await using (var lockCommand = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@route, 0));",
            connection,
            transaction))
        {
            lockCommand.Parameters.AddWithValue("@route", route);
            await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Match the reader's governing request, including its legacy null-pointer fallback.
        // A route-less accepted request withdraws the old claim in this same transaction.
        var sql = $"""
            SELECT item_id
            FROM (
                SELECT DISTINCT ON (publication.item_id)
                       publication.item_id, publication.intent, publication.created_at,
                       publication.request_id, publication.governs_studio_routes
                FROM {_publicationRequestsTable} AS publication
                JOIN {_itemsTable} AS item ON item.item_id = publication.item_id
                WHERE publication.status = @status
                  AND (item.governing_publication_request_id IS NULL
                       OR publication.request_id = item.governing_publication_request_id)
                  AND publication.item_id IN (
                      SELECT item_id
                      FROM {_publicationRequestsTable}
                      WHERE status = @status
                        AND intent ->> 'route' = @route)
                ORDER BY publication.item_id, publication.created_at DESC,
                         publication.request_id DESC
            ) AS governing
            WHERE governing.intent ->> 'route' = @route
              AND governing.governs_studio_routes
            ORDER BY governing.created_at DESC, governing.request_id DESC
            LIMIT 1
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@status", ToDbPublicationStatus(StudioPublicationRequestStatus.Accepted));
        command.Parameters.AddWithValue("@route", route);
        var owner = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (owner is Guid owningItemId && owningItemId != request.ItemId)
        {
            throw new StudioPublicationRouteConflictException(route, request.ItemId, owningItemId);
        }
    }

    public async Task<StudioPublicationRequest?> GetPublicationRequestAsync(
        Guid itemId,
        Guid versionId,
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT request_id, item_id, version_id, intent, status, validation,
                   warning_acknowledgement, requested_by, created_at, deployment_id,
                   governs_studio_routes
            FROM {_publicationRequestsTable}
            WHERE request_id = @request_id
              AND item_id = @item_id
              AND version_id = @version_id
            """;
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@request_id", requestId);
        command.Parameters.AddWithValue("@item_id", itemId);
        command.Parameters.AddWithValue("@version_id", versionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadPublicationRequest(reader)
            : null;
    }

    public async Task<StudioPublicationRequest?> GetActivePublicationRequestByRouteAsync(
        string route,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(route);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await PostgresPromotionSchema.ResolveAsync(lease.Connection, _promotionSchema, cancellationToken).ConfigureAwait(false);
        var deploymentsTable = SchemaSearchPath.QualifyTable("promotion_deployments", schema);

        // The item row records the accepted request that last moved its published pointer.
        // DISTINCT ON retains timestamp ordering only for legacy items without that pointer;
        // the outer filter excludes items since republished to another route or no route.
        // CreatePublicationRequestAsync rejects a claim by another item.
        var sql = $"""
            SELECT governing.request_id, governing.item_id, governing.version_id,
                   governing.intent, governing.status, governing.validation,
                   governing.warning_acknowledgement, governing.requested_by,
                   governing.created_at,
                   governing.deployment_id,
                   governing.governs_studio_routes,
                   active.deployment_id AS active_deployment_id
            FROM (
                SELECT DISTINCT ON (publication.item_id)
                       publication.request_id, publication.item_id, publication.version_id,
                       publication.intent, publication.status, publication.validation,
                       publication.warning_acknowledgement, publication.requested_by,
                       publication.created_at, publication.deployment_id,
                       publication.governs_studio_routes
                FROM {_publicationRequestsTable} AS publication
                JOIN {_itemsTable} AS item ON item.item_id = publication.item_id
                WHERE publication.status = @status
                  AND (item.governing_publication_request_id IS NULL
                       OR publication.request_id = item.governing_publication_request_id)
                  AND publication.item_id IN (
                      SELECT item_id
                      FROM {_publicationRequestsTable}
                      WHERE status = @status
                        AND intent ->> 'route' = @route)
                ORDER BY publication.item_id, publication.created_at DESC,
                         publication.request_id DESC
            ) AS governing
            LEFT JOIN LATERAL (
                SELECT deployment_id
                FROM {deploymentsTable}
                WHERE source_kind = @studio_source_kind
                  AND status = @active_status
                  AND target_id = @target_id
                  AND document -> 'source' ->> 'studioItemId' = governing.item_id::text
                LIMIT 1
            ) AS active ON TRUE
            WHERE governing.intent ->> 'route' = @route
              AND governing.governs_studio_routes
            ORDER BY governing.created_at DESC, governing.request_id DESC
            LIMIT 1
            """;
        await using var command = new NpgsqlCommand(sql, lease.Connection);
        command.Parameters.AddWithValue("@status", ToDbPublicationStatus(StudioPublicationRequestStatus.Accepted));
        command.Parameters.AddWithValue("@route", route);
        command.Parameters.AddWithValue("@studio_source_kind", DeploymentSourceKind.StudioPublishedVersion.ToString());
        command.Parameters.AddWithValue("@active_status", DeploymentStatus.Active.ToString());
        command.Parameters.AddWithValue("@target_id", DeploymentTarget.ForStudioPublishedRoute(route).TargetId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadPublicationRequest(reader, includeActiveDeployment: true)
            : null;
    }

    private static StudioPublicationRequest ReadPublicationRequest(
        NpgsqlDataReader reader,
        bool includeActiveDeployment = false)
        => new()
        {
            RequestId = reader.GetGuid(0),
            ItemId = reader.GetGuid(1),
            VersionId = reader.GetGuid(2),
            Intent = reader.IsDBNull(3)
                ? null
                : JsonSerializer.Deserialize(reader.GetString(3), StudioJsonContext.Default.StudioPublicationIntent),
            Status = FromDbPublicationStatus(reader.GetString(4)),
            Validation = JsonSerializer.Deserialize(reader.GetString(5), StudioJsonContext.Default.StudioValidationSummary)
                ?? StudioValidationSummary.NotValidated,
            WarningAcknowledgement = reader.IsDBNull(6) ? null : reader.GetString(6),
            RequestedBy = reader.IsDBNull(7) ? null : reader.GetString(7),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(8),
            DeploymentId = reader.IsDBNull(9) ? null : reader.GetString(9),
            GovernsStudioRoutes = reader.GetBoolean(10),
            ActiveDeploymentId = includeActiveDeployment && !reader.IsDBNull(11)
                ? reader.GetString(11)
                : null,
        };

    public async Task<StudioRollbackRequest> RollbackAsync(
        Guid itemId,
        Guid targetVersionId,
        StudioRollbackPointer target,
        string? actorId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        if (!StudioPackageEnumHelpers.IsDefined(target))
        {
            throw new ArgumentException("Rollback pointer is not supported.", nameof(target));
        }

        var rollbackPointer = ToDbRollbackPointer(target);
        var now = DateTimeOffset.UtcNow;
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        try
        {
            var targetVersion = await GetVersionForPublicationAsync(
                connection, transaction, itemId, targetVersionId, cancellationToken).ConfigureAwait(false);
            if (targetVersion is null)
            {
                throw new KeyNotFoundException("Studio content version was not found.");
            }

            var updateCurrent = target is StudioRollbackPointer.Current or StudioRollbackPointer.Both;
            var updatePublished = target is StudioRollbackPointer.Published or StudioRollbackPointer.Both;
            await UpdatePointersAsync(
                connection,
                transaction,
                itemId,
                updateCurrent ? targetVersionId : null,
                updatePublished ? targetVersionId : null,
                actorId,
                now,
                updateCurrent,
                updatePublished,
                expectedCurrentVersionId: null,
                cancellationToken).ConfigureAwait(false);

            var pointers = await GetPointersAsync(connection, transaction, itemId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Studio content item was not found.");
            var request = new StudioRollbackRequest
            {
                RequestId = Guid.NewGuid(),
                ItemId = itemId,
                TargetVersionId = targetVersionId,
                Target = target,
                Pointers = pointers,
                RequestedBy = actorId,
                Reason = reason,
                CreatedAt = now,
            };

            var insertSql = $"""
                INSERT INTO {_rollbackRequestsTable}
                    (request_id, item_id, target_version_id, pointer,
                     current_version_id, published_version_id, requested_by, reason, created_at,
                     deployment_id)
                VALUES
                    (@request_id, @item_id, @target_version_id, @pointer,
                     @current_version_id, @published_version_id, @requested_by, @reason, @created_at,
                     @deployment_id)
                """;
            await using (var command = new NpgsqlCommand(insertSql, connection, transaction))
            {
                command.Parameters.AddWithValue("@request_id", request.RequestId);
                command.Parameters.AddWithValue("@item_id", itemId);
                command.Parameters.AddWithValue("@target_version_id", targetVersionId);
                command.Parameters.AddWithValue("@pointer", rollbackPointer);
                command.Parameters.AddWithValue("@current_version_id", (object?)pointers.CurrentVersionId ?? DBNull.Value);
                command.Parameters.AddWithValue("@published_version_id", (object?)pointers.PublishedVersionId ?? DBNull.Value);
                command.Parameters.AddWithValue("@requested_by", (object?)actorId ?? DBNull.Value);
                command.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
                command.Parameters.AddWithValue("@created_at", now);
                command.Parameters.Add(new NpgsqlParameter("@deployment_id", NpgsqlDbType.Text)
                { Value = DBNull.Value });
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (updatePublished)
            {
                var successor = await ReconcileHostedRollbackAsync(
                    connection, transaction, targetVersion, pointers, request.RequestId, actorId,
                    cancellationToken).ConfigureAwait(false);
                if (successor is not null)
                {
                    var updateSql = $"UPDATE {_rollbackRequestsTable} SET deployment_id = @deployment_id WHERE request_id = @request_id";
                    await using var update = new NpgsqlCommand(updateSql, connection, transaction);
                    update.Parameters.AddWithValue("@deployment_id", successor.DeploymentId);
                    update.Parameters.AddWithValue("@request_id", request.RequestId);
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    request = request with { DeploymentId = successor.DeploymentId };
                }
            }

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return request;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async Task UpsertItemAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        string packageKey,
        string? workspaceId,
        StudioPackageFamily family,
        Guid? currentVersionId,
        Guid? publishedVersionId,
        string? ownerId,
        string? tenantId,
        string? createdBy,
        string? updatedBy,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken,
        string? expectedExistingOwnerId = null,
        bool expectedExistingItemPresent = false,
        bool enforceCreationOwnerFence = false)
    {
        // owner_id is intentionally set only on INSERT and left out of the ON CONFLICT UPDATE
        // clause: ownership is populated once, on create, from the authenticated principal
        // and is immutable thereafter -- a later draft/version upsert for
        // the same item must never silently transfer ownership.
        var sql = $"""
            INSERT INTO {_itemsTable}
                (item_id, package_key, workspace_id, family, current_version_id, published_version_id,
                 owner_id, tenant_id, created_by, updated_by, created_at, updated_at)
            VALUES
                (@item_id, @package_key, @workspace_id, @family, @current_version_id, @published_version_id,
                 @owner_id, @tenant_id, @created_by, @updated_by, @created_at, @updated_at)
            ON CONFLICT (item_id) DO UPDATE
            SET package_key = CASE
                    WHEN NOT @enforce_creation_owner_fence
                         OR {_itemsTable}.owner_id IS NOT DISTINCT FROM EXCLUDED.owner_id
                    THEN EXCLUDED.package_key ELSE {_itemsTable}.package_key END,
                workspace_id = CASE
                    WHEN NOT @enforce_creation_owner_fence
                         OR {_itemsTable}.owner_id IS NOT DISTINCT FROM EXCLUDED.owner_id
                    THEN EXCLUDED.workspace_id ELSE {_itemsTable}.workspace_id END,
                family = CASE
                    WHEN NOT @enforce_creation_owner_fence
                         OR {_itemsTable}.owner_id IS NOT DISTINCT FROM EXCLUDED.owner_id
                    THEN EXCLUDED.family ELSE {_itemsTable}.family END,
                updated_by = CASE
                    WHEN NOT @enforce_creation_owner_fence
                         OR {_itemsTable}.owner_id IS NOT DISTINCT FROM EXCLUDED.owner_id
                    THEN EXCLUDED.updated_by ELSE {_itemsTable}.updated_by END,
                updated_at = CASE
                    WHEN NOT @enforce_creation_owner_fence
                         OR {_itemsTable}.owner_id IS NOT DISTINCT FROM EXCLUDED.owner_id
                    THEN EXCLUDED.updated_at ELSE {_itemsTable}.updated_at END
            WHERE NOT @enforce_creation_owner_fence
               OR {_itemsTable}.owner_id IS NOT DISTINCT FROM EXCLUDED.owner_id
               OR (@expected_existing_item_present
                   AND {_itemsTable}.owner_id IS NOT DISTINCT FROM @expected_existing_owner_id)
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        command.Parameters.AddWithValue("@package_key", packageKey);
        command.Parameters.AddWithValue("@workspace_id", (object?)workspaceId ?? DBNull.Value);
        command.Parameters.AddWithValue("@family", ToDbFamily(family));
        command.Parameters.AddWithValue("@current_version_id", (object?)currentVersionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@published_version_id", (object?)publishedVersionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@owner_id", (object?)ownerId ?? DBNull.Value);
        // tenant_id follows owner_id: recorded once on INSERT and never rewritten by a later
        // draft/version upsert, so an item cannot be moved between tenants.
        command.Parameters.AddWithValue("@tenant_id", (object?)tenantId ?? DBNull.Value);
        command.Parameters.AddWithValue("@expected_existing_owner_id", (object?)expectedExistingOwnerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@expected_existing_item_present", expectedExistingItemPresent);
        command.Parameters.AddWithValue("@enforce_creation_owner_fence", enforceCreationOwnerFence);
        command.Parameters.AddWithValue("@created_by", (object?)createdBy ?? DBNull.Value);
        command.Parameters.AddWithValue("@updated_by", (object?)updatedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("@created_at", createdAt);
        command.Parameters.AddWithValue("@updated_at", updatedAt);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 0)
        {
            // Keep the immutable owner check atomic with the upsert. In
            // particular, two callers that both observed an absent item must
            // not create drafts under different owners for the same item id.
            throw new StudioCompositionConflictException("Studio content item is owned by another caller.");
        }
    }

    private async Task LockItemAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT 1 FROM {_itemsTable} WHERE item_id = @item_id FOR UPDATE";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            throw new KeyNotFoundException("Studio content item was not found.");
        }
    }

    private async Task UpdatePointersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        Guid? currentVersionId,
        Guid? publishedVersionId,
        string? actorId,
        DateTimeOffset updatedAt,
        bool updateCurrent,
        bool updatePublished,
        Guid? expectedCurrentVersionId,
        CancellationToken cancellationToken,
        Guid? governingPublicationRequestId = null)
    {
        var currentClause = updateCurrent ? "current_version_id = @current_version_id," : string.Empty;
        var publishedClause = updatePublished ? "published_version_id = @published_version_id," : string.Empty;
        var governingClause = governingPublicationRequestId is null
            ? string.Empty
            : "governing_publication_request_id = @governing_publication_request_id,";
        // Compare-and-set predicate. Only appended when the caller supplies an
        // expectation, so pointer writes with no approved-pointer contract keep their prior SQL.
        var expectedClause = expectedCurrentVersionId is null
            ? string.Empty
            : " AND current_version_id = @expected_current_version_id";
        var sql = $"""
            UPDATE {_itemsTable}
            SET {currentClause}
                {publishedClause}
                {governingClause}
                updated_by = @updated_by,
                updated_at = @updated_at
            WHERE item_id = @item_id{expectedClause}
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        command.Parameters.AddWithValue("@current_version_id", (object?)currentVersionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@published_version_id", (object?)publishedVersionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@updated_by", (object?)actorId ?? DBNull.Value);
        command.Parameters.AddWithValue("@updated_at", updatedAt);
        if (expectedCurrentVersionId is { } expectedCurrent)
        {
            command.Parameters.AddWithValue("@expected_current_version_id", expectedCurrent);
        }
        if (governingPublicationRequestId is { } governingRequest)
        {
            command.Parameters.AddWithValue("@governing_publication_request_id", governingRequest);
        }

        var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (rows != 0)
        {
            return;
        }

        if (expectedCurrentVersionId is null)
        {
            throw new KeyNotFoundException("Studio content item was not found.");
        }

        // Zero rows with a CAS predicate is ambiguous: either the item vanished or its pointer
        // moved. Re-read inside the same transaction so the caller gets the right typed failure.
        var actualCurrentVersionId = await ReadCurrentVersionIdAsync(
            connection, transaction, itemId, cancellationToken).ConfigureAwait(false);
        if (actualCurrentVersionId is null && !await ItemExistsAsync(
                connection, transaction, itemId, cancellationToken).ConfigureAwait(false))
        {
            throw new KeyNotFoundException("Studio content item was not found.");
        }

        throw new StudioPublicationPointerConflictException(itemId, expectedCurrentVersionId, actualCurrentVersionId);
    }

    private async Task<Guid?> ReadCurrentVersionIdAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT current_version_id FROM {_itemsTable} WHERE item_id = @item_id",
            connection,
            transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is Guid current ? current : null;
    }

    private async Task<bool> ItemExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT 1 FROM {_itemsTable} WHERE item_id = @item_id",
            connection,
            transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task InsertCheckpointVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid versionId,
        StudioVersionCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        if (checkpoint.OperationCursor < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(checkpoint),
                checkpoint.OperationCursor,
                "Checkpoint operation cursor must be non-negative.");
        }

        var sql = $"""
            INSERT INTO {_checkpointVersionsTable}
                (map_id, checkpoint_cursor, version_id, created_at)
            VALUES
                (@map_id, @checkpoint_cursor, @version_id, @created_at)
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@map_id", checkpoint.MapId);
        command.Parameters.AddWithValue("@checkpoint_cursor", checkpoint.OperationCursor);
        command.Parameters.AddWithValue("@version_id", versionId);
        command.Parameters.AddWithValue("@created_at", DateTimeOffset.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task InsertDependencySidecarsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        Guid versionId,
        IReadOnlyList<StudioPackageDependency> dependencies,
        CancellationToken cancellationToken)
    {
        if (dependencies.Count == 0)
        {
            return;
        }

        var sql = $"""
            INSERT INTO {_dependenciesTable}
                (version_id, item_id, dependency_kind, dependency_ref, dependency_version_id, required)
            VALUES
                (@version_id, @item_id, @dependency_kind, @dependency_ref, @dependency_version_id, @required)
            ON CONFLICT DO NOTHING
            """;
        foreach (var dependency in dependencies)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("@version_id", versionId);
            command.Parameters.AddWithValue("@item_id", itemId);
            command.Parameters.AddWithValue("@dependency_kind", dependency.Kind);
            command.Parameters.AddWithValue("@dependency_ref", dependency.Ref);
            command.Parameters.AddWithValue("@dependency_version_id", (object?)dependency.VersionId ?? DBNull.Value);
            command.Parameters.AddWithValue("@required", dependency.Required);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(Guid ItemId, long Generation)?> GetDraftStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid draftId,
        bool lockRow,
        CancellationToken cancellationToken)
    {
        var lockClause = lockRow ? " FOR UPDATE" : string.Empty;
        var sql = $"""
            SELECT item_id, generation
            FROM {_draftsTable}
            WHERE draft_id = @draft_id
            {lockClause}
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@draft_id", draftId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetGuid(0), reader.GetInt64(1))
            : null;
    }

    private async Task<int> NextVersionNumberAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT COALESCE(MAX(version_number), 0) + 1 FROM {_versionsTable} WHERE item_id = @item_id";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task<StudioContentItemPointers?> GetPointersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT item_id, current_version_id, published_version_id, owner_id, tenant_id
            FROM {_itemsTable}
            WHERE item_id = @item_id
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadPointers(reader)
            : null;
    }

    private static StudioPackageDraft ReadDraft(NpgsqlDataReader reader)
    {
        var envelope = JsonSerializer.Deserialize(
                reader.GetString(6),
                StudioJsonContext.Default.StudioPackageEnvelope)
            ?? throw new InvalidDataException("Studio package draft envelope was empty.");
        var validation = JsonSerializer.Deserialize(
                reader.GetString(7),
                StudioJsonContext.Default.StudioValidationSummary)
            ?? StudioValidationSummary.NotValidated;

        return new StudioPackageDraft
        {
            DraftId = reader.GetGuid(0),
            ItemId = reader.GetGuid(1),
            PackageKey = reader.GetString(2),
            WorkspaceId = reader.IsDBNull(3) ? null : reader.GetString(3),
            OwnerId = reader.IsDBNull(4) ? null : reader.GetString(4),
            Family = FromDbFamily(reader.GetString(5)),
            Envelope = envelope,
            Validation = validation,
            BaseVersionId = reader.IsDBNull(8) ? null : reader.GetGuid(8),
            Generation = reader.GetInt64(9),
            CreatedBy = reader.IsDBNull(10) ? null : reader.GetString(10),
            UpdatedBy = reader.IsDBNull(11) ? null : reader.GetString(11),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(12),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(13),
            TenantId = reader.IsDBNull(14) ? null : reader.GetString(14),
        };
    }

    // The canonical hash input is read only by the single-version read; list
    // and checkpoint reads leave it out so enumerations do not ship every envelope twice.
    private static StudioContentVersion ReadVersion(NpgsqlDataReader reader, bool includeHashInput = false)
    {
        var envelope = JsonSerializer.Deserialize(
                reader.GetString(7),
                StudioJsonContext.Default.StudioPackageEnvelope)
            ?? throw new InvalidDataException("Studio content version envelope was empty.");
        var validation = JsonSerializer.Deserialize(
                reader.GetString(8),
                StudioJsonContext.Default.StudioValidationSummary)
            ?? StudioValidationSummary.NotValidated;
        var dependencies = JsonSerializer.Deserialize(
                reader.GetString(9),
                StudioJsonContext.Default.StudioPackageDependencyArray)
            ?? Array.Empty<StudioPackageDependency>();
        var provenance = JsonSerializer.Deserialize(
                reader.GetString(10),
                StudioJsonContext.Default.StudioProvenanceRefArray)
            ?? Array.Empty<StudioProvenanceRef>();
        var contentHash = reader.GetString(6);
        string? contentHashInput = null;
        if (includeHashInput)
        {
            // A version saved before the input was persisted (migration 126) has none; rebuild
            // it only when the re-serialized envelope still hashes to the stored digest.
            contentHashInput = reader.IsDBNull(17)
                ? StudioPackageHash.TryRebuildInput(envelope, contentHash)
                : Convert.ToBase64String(reader.GetFieldValue<byte[]>(17));
        }

        return new StudioContentVersion
        {
            VersionId = reader.GetGuid(0),
            ItemId = reader.GetGuid(1),
            PackageKey = reader.GetString(2),
            WorkspaceId = reader.IsDBNull(3) ? null : reader.GetString(3),
            OwnerId = reader.IsDBNull(4) ? null : reader.GetString(4),
            VersionNumber = reader.GetInt32(5),
            ContentHash = contentHash,
            ContentHashInput = contentHashInput,
            Envelope = envelope,
            Validation = validation,
            Dependencies = dependencies,
            Provenance = provenance,
            SourceDraftId = reader.IsDBNull(11) ? null : reader.GetGuid(11),
            BaseVersionId = reader.IsDBNull(12) ? null : reader.GetGuid(12),
            ChangeNote = reader.IsDBNull(13) ? null : reader.GetString(13),
            CreatedBy = reader.IsDBNull(14) ? null : reader.GetString(14),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(15),
            TenantId = reader.IsDBNull(16) ? null : reader.GetString(16),
        };
    }

    private static StudioContentItemPointers ReadPointers(NpgsqlDataReader reader)
        => new()
        {
            ItemId = reader.GetGuid(0),
            CurrentVersionId = reader.IsDBNull(1) ? null : reader.GetGuid(1),
            PublishedVersionId = reader.IsDBNull(2) ? null : reader.GetGuid(2),
            OwnerId = reader.IsDBNull(3) ? null : reader.GetString(3),
            TenantId = reader.IsDBNull(4) ? null : reader.GetString(4),
        };

    private static string VersionSelectSql(string versionsTable, bool includeHashInput = false) => $"""
        SELECT version_id, item_id, package_key, workspace_id, owner_id, version_number, content_hash,
               envelope, validation, dependencies, provenance,
               source_draft_id, base_version_id, change_note, created_by, created_at, tenant_id{(includeHashInput ? ", content_hash_input" : string.Empty)}
        FROM {versionsTable}
        """;

    private static string SerializeEnvelope(StudioPackageEnvelope envelope)
        => JsonSerializer.Serialize(envelope, StudioJsonContext.Default.StudioPackageEnvelope);

    private static string SerializeValidation(StudioValidationSummary validation)
        => JsonSerializer.Serialize(validation, StudioJsonContext.Default.StudioValidationSummary);

    private static string ToDbFamily(StudioPackageFamily family) => family switch
    {
        StudioPackageFamily.Query => "query",
        StudioPackageFamily.Analysis => "analysis",
        StudioPackageFamily.Map => "map",
        StudioPackageFamily.Dashboard => "dashboard",
        StudioPackageFamily.Report => "report",
        StudioPackageFamily.Form => "form",
        StudioPackageFamily.App => "app",
        StudioPackageFamily.Workflow => "workflow",
        StudioPackageFamily.Geoprocessing => "gp",
        StudioPackageFamily.Etl => "etl",
        _ => throw new ArgumentException("Unsupported Studio package family.", nameof(family)),
    };

    private static StudioPackageFamily FromDbFamily(string family) => family switch
    {
        "query" => StudioPackageFamily.Query,
        "analysis" => StudioPackageFamily.Analysis,
        "map" => StudioPackageFamily.Map,
        "dashboard" => StudioPackageFamily.Dashboard,
        "report" => StudioPackageFamily.Report,
        "form" => StudioPackageFamily.Form,
        "app" => StudioPackageFamily.App,
        "workflow" => StudioPackageFamily.Workflow,
        "gp" => StudioPackageFamily.Geoprocessing,
        "etl" => StudioPackageFamily.Etl,
        _ => throw new InvalidDataException("Unsupported Studio package family in storage."),
    };

    private static string ToDbPublicationStatus(StudioPublicationRequestStatus status) => status switch
    {
        StudioPublicationRequestStatus.Accepted => "accepted",
        StudioPublicationRequestStatus.Pending => "pending",
        StudioPublicationRequestStatus.Rejected => "rejected",
        _ => throw new ArgumentException("Unsupported Studio publication status.", nameof(status)),
    };

    private static StudioPublicationRequestStatus FromDbPublicationStatus(string status) => status switch
    {
        "accepted" => StudioPublicationRequestStatus.Accepted,
        "pending" => StudioPublicationRequestStatus.Pending,
        "rejected" => StudioPublicationRequestStatus.Rejected,
        _ => throw new InvalidDataException("Unsupported Studio publication status in storage."),
    };

    private static string ToDbRollbackPointer(StudioRollbackPointer target) => target switch
    {
        StudioRollbackPointer.Current => "current",
        StudioRollbackPointer.Published => "published",
        StudioRollbackPointer.Both => "both",
        _ => throw new ArgumentException("Unsupported Studio rollback pointer.", nameof(target)),
    };
}
