// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Attachments;
using NetTopologySuite.IO;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private async Task<Feature> CreateWithConnectionAsync(
        int layerId,
        Feature feature,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var layerSrid = await _cacheManager.GetLayerSridAsync(layerId, cancellationToken).ConfigureAwait(false);
        ValidateGeometrySrid(feature.Geometry, layerSrid);
        var geometryValueExpression = _geometryProcessor.GetGeometryWriteExpression(geometryStorageType, "$2", layerSrid);

        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
        var (idColumn, idValue) = feature.CreateUnderOwnId ? (", objectid", ", $4") : (string.Empty, string.Empty);
        var sql = $@"
            WITH inserted AS (
                INSERT INTO {_tableName} (layer_id, geometry, attributes{idColumn})
                VALUES ($1, {geometryValueExpression}, $3{idValue})
                RETURNING objectid, {geometrySelect}, attributes
            )
            SELECT objectid, geometry, attributes,
                   pg_advisory_xact_lock(
                       hashtextextended($1::text || ':' || objectid::text, 0)) AS feature_lock
            FROM inserted";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        var geometryParam = new NpgsqlParameter
        {
            Value = feature.Geometry ?? (object)DBNull.Value,
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea
        };
        command.Parameters.Add(geometryParam);

        // Serialize to JSON string and pass as JSONB parameter (AOT-compatible with source generators)
        var attributesDictionary = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        var attributesJson = SerializeToJsonString(attributesDictionary);
        var attributesParam = new NpgsqlParameter { Value = attributesJson, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb };
        command.Parameters.Add(attributesParam);
        if (feature.CreateUnderOwnId)
        {
            command.Parameters.AddWithValue(feature.Id);
        }

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Failed to create feature: no result returned");
            }

            return ReadFeature(reader, _writtenRow);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ResourceConflictException("Feature creation conflicted with existing data.", ex);
        }
        catch (PostgresException ex) when (IsGeometryNotNullViolation(ex))
        {
            // A null-geometry create against a non-nullable geometry column surfaces as
            // a clean validation error rather than a raw provider constraint violation.
            // This maps only the database's own decision (the NOT NULL constraint
            // actually fired), so nullable geometry columns still accept valid
            // attribute-only creates with no client-side gate.
            throw new GeometryRequiredForCreateException(ex);
        }
    }

    private static string? OwnerMatchExpression(OwnerEditGuard? guard, string attributesSql, int fieldParameter, int valueParameter)
    {
        if (guard is null)
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"lower(coalesce((SELECT owner_attr.value FROM jsonb_each_text({attributesSql}) AS owner_attr(key, value) WHERE lower(owner_attr.key) = lower(${fieldParameter}) LIMIT 1), '')) = lower(${valueParameter})");
    }

    private static void AddOwnerGuardParameters(NpgsqlCommand command, OwnerEditGuard? guard)
    {
        if (guard is null)
        {
            return;
        }

        command.Parameters.AddWithValue(guard.Value.Field);
        command.Parameters.AddWithValue(guard.Value.Expected);
    }

    private async Task<Feature> UpdateWithConnectionAsync(
        int layerId,
        Feature feature,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        OwnerEditGuard? ownerGuard,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var layerSrid = await _cacheManager.GetLayerSridAsync(layerId, cancellationToken).ConfigureAwait(false);
        ValidateGeometrySrid(feature.Geometry, layerSrid);
        var geometryValueExpression = _geometryProcessor.GetGeometryWriteExpression(geometryStorageType, "$3", layerSrid);
        if (geometryStorageType == GeometryStorageType.Geometry && !layerSrid.HasValue)
        {
            // ST_AsBinary omits the SRID from a pre-read geometry. When an update reuses that
            // geometry, retain the stored row's SRID instead of writing SRID 0; expression indexes
            // may evaluate ST_Transform as part of the UPDATE even though the geometry is unchanged.
            const string inputGeometry = "ST_GeomFromEWKB($3)";
            geometryValueExpression = $"ST_SetSRID({inputGeometry}, COALESCE(NULLIF(ST_SRID({inputGeometry}), 0), NULLIF(ST_SRID(geometry), 0), 0))";
        }

        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
        var ownerMatch = OwnerMatchExpression(ownerGuard, "attributes", 6, 7);
        var ownerClause = ownerMatch is null ? string.Empty : " AND " + ownerMatch;
        var sql = $@"
            UPDATE {_tableName}
            SET geometry = {geometryValueExpression}, attributes = {KeptAttributesExpression("attributes", 5)} || $4
            WHERE layer_id = $1 AND objectid = $2{ownerClause}
            RETURNING objectid, {geometrySelect}, attributes";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(feature.Id);
        var geometryParam = new NpgsqlParameter
        {
            Value = feature.Geometry ?? (object)DBNull.Value,
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea
        };
        command.Parameters.Add(geometryParam);

        var attributesDictionary = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        var attributesJson = SerializeToJsonString(attributesDictionary);
        var attributesParam = new NpgsqlParameter { Value = attributesJson, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb };
        command.Parameters.Add(attributesParam);
        command.Parameters.Add(KeptAttributeNames(feature));
        AddOwnerGuardParameters(command, ownerGuard);

        return await ExecuteUpdateCommandAsync(
                command,
                new UpdateCommandTarget { LayerId = layerId, FeatureId = feature.Id },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private readonly struct UpdateCommandTarget
    {
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
    }

    private async Task<Feature> ExecuteUpdateCommandAsync(
        NpgsqlCommand command,
        UpdateCommandTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new ResourceNotFoundException($"Feature with ID {target.FeatureId} not found in layer {target.LayerId}");
            }

            return ReadFeature(reader, _writtenRow);
        }
        catch (PostgresException ex) when (IsGeometryNotNullViolation(ex))
        {
            // A null-geometry update against a non-nullable geometry column surfaces as
            // a clean validation error rather than a raw provider constraint violation.
            // This maps only the database's own decision (the NOT NULL constraint
            // actually fired), so nullable geometry columns can still clear geometry.
            throw new GeometryRequiredForUpdateException(ex);
        }
    }

    private async Task<DeleteOutcome> DeleteWithConnectionAsync(
        int layerId,
        long featureId,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        OwnerEditGuard? ownerGuard,
        CancellationToken cancellationToken)
    {
        // When an outbox scope is active we use DELETE ... RETURNING to capture
        // the pre-delete snapshot inside the same statement so the dispatcher can
        // emit a delete event whose payload reflects the row that actually existed.
        // This avoids a second round-trip and removes the TOCTOU window where a
        // concurrent vacuum or a follow-up delete could erase the snapshot.
        // TryUseTransactionalOutbox throws when scope is active but the repository is
        // missing so the wiring error surfaces here instead of silently downgrading to
        // a no-snapshot DELETE that would still skip the outbox row.
        var captureSnapshot = TryUseTransactionalOutbox(out _);

        if (captureSnapshot)
        {
            var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
            var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
            var ownerMatch = OwnerMatchExpression(ownerGuard, "attributes", 3, 4);
            var ownerClause = ownerMatch is null ? string.Empty : " AND " + ownerMatch;
            var sqlReturning = $@"
                DELETE FROM {_tableName}
                WHERE layer_id = $1 AND objectid = $2{ownerClause}
                RETURNING objectid, {geometrySelect}, attributes";

            await using var commandReturning = new NpgsqlCommand(sqlReturning, connection)
            {
                Transaction = transaction
            };
            ApplyCommandTimeout(commandReturning, _queryTimeoutSeconds);
            commandReturning.Parameters.AddWithValue(layerId);
            commandReturning.Parameters.AddWithValue(featureId);
            AddOwnerGuardParameters(commandReturning, ownerGuard);

            await using var reader = await commandReturning.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new DeleteOutcome(false, null);
            }

            var snapshot = ReadFeature(reader, _writtenRow);
            return new DeleteOutcome(true, snapshot);
        }

        var deleteOwnerMatch = OwnerMatchExpression(ownerGuard, "attributes", 3, 4);
        var deleteOwnerClause = deleteOwnerMatch is null ? string.Empty : " AND " + deleteOwnerMatch;
        var sql = $@"
            DELETE FROM {_tableName}
            WHERE layer_id = $1 AND objectid = $2{deleteOwnerClause}";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(featureId);
        AddOwnerGuardParameters(command, ownerGuard);

        var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
        return new DeleteOutcome(rowsAffected > 0, null);
    }

    private readonly record struct DeleteOutcome(
        bool Deleted,
        Feature? Snapshot,
        IReadOnlyList<DeletedAttachmentBlob>? AttachmentBlobs = null);

    private async Task<DeleteOutcome> CaptureDeletedAttachmentsAsync(
        int layerId,
        long featureId,
        NpgsqlConnection connection,
        NpgsqlTransaction? statementTransaction,
        NpgsqlTransaction? batchTransaction,
        DeleteOutcome deleted,
        CancellationToken cancellationToken)
    {
        if (!deleted.Deleted || _attachmentCleanup is null)
        {
            return deleted;
        }

        var blobs = await _attachmentCleanup.DeleteRowsAsync(
            connection,
            statementTransaction,
            layerId,
            featureId,
            cancellationToken).ConfigureAwait(false);
        if (batchTransaction is not null)
        {
            StageAttachmentBlobs(batchTransaction, blobs);
            return deleted;
        }

        return blobs.Count == 0 ? deleted : deleted with { AttachmentBlobs = blobs };
    }

    internal void StageAttachmentBlobs(NpgsqlTransaction batchTransaction, IReadOnlyList<DeletedAttachmentBlob> blobs)
    {
        if (blobs.Count == 0)
        {
            return;
        }

        if (_attachmentBlobTransaction is not null && !ReferenceEquals(_attachmentBlobTransaction, batchTransaction))
        {
            throw new InvalidOperationException(
                "Attachment cleanup is already staged for a different edit transaction.");
        }

        _attachmentBlobTransaction = batchTransaction;
        _pendingAttachmentBlobs.Hold(blobs, batchTransactionOpen: true);
    }

    private Task ReleaseCommittedAttachmentBlobsAsync(IReadOnlyList<DeletedAttachmentBlob>? blobs)
    {
        if (blobs is not { Count: > 0 } || _attachmentCleanup is null)
        {
            return Task.CompletedTask;
        }

        // The feature row and attachment rows are already durable. Blob failure is an orphan,
        // not an edit failure, and must not replace a partial autocommit receipt.
        return _attachmentCleanup.DeleteBlobsAsync(blobs, CancellationToken.None);
    }

    private Task FlushPendingAttachmentBlobsAsync(NpgsqlTransaction transaction)
    {
        if (!ReferenceEquals(_attachmentBlobTransaction, transaction))
        {
            return Task.CompletedTask;
        }

        _attachmentBlobTransaction = null;
        return ReleaseCommittedAttachmentBlobsAsync(_pendingAttachmentBlobs.TakeForConfirmedCommit());
    }

    private void DiscardPendingAttachmentBlobs(NpgsqlTransaction transaction)
    {
        if (!ReferenceEquals(_attachmentBlobTransaction, transaction))
        {
            return;
        }

        _attachmentBlobTransaction = null;
        _pendingAttachmentBlobs.Discard();
    }

    private async Task CommitAndReleaseAttachmentBlobsAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var committed = false;
        try
        {
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                DiscardPendingAttachmentBlobs(transaction);
            }
        }

        await FlushPendingAttachmentBlobsAsync(transaction).ConfigureAwait(false);
    }
}
