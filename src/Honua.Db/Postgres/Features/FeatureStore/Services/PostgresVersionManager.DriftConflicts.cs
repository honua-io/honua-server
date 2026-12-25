// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private readonly record struct DriftedRows(Guid VersionId, IReadOnlyList<(int LayerId, long ObjectId)> Keys);

    private async Task<VersionReconcileConflict> ReadRefusedMergeAsync(
        Guid versionId,
        FieldMerge merge,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var drifted = await ReadDriftConflictsAsync(
            new VersionCommandScope(connection, Transaction: null),
            new DriftedRows(versionId, [(merge.LayerId, merge.ObjectId)]),
            cancellationToken).ConfigureAwait(false);
        return drifted.Count > 0
            ? drifted[0].ToReport()
            : new VersionReconcileConflict(merge.LayerId, merge.ObjectId, ReplicaConflictType.Attribute);
    }

    private async Task PersistDriftBlockedConflictsAsync(
        Guid versionId,
        IReadOnlyList<(int LayerId, long ObjectId)> keys,
        CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return;
        }

        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using var _ = txConnection;
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var __ = transaction;

        var drifted = await ReadDriftConflictsAsync(
            new VersionCommandScope(txConnection.RequireNpgsqlConnection(), transaction),
            new DriftedRows(versionId, keys),
            cancellationToken).ConfigureAwait(false);
        foreach (var conflict in drifted)
        {
            await InsertPendingConflictAsync(transaction, (versionId, conflict.ToReport()), cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<OverlapConflict>> ReadDriftConflictsAsync(
        VersionCommandScope scope,
        DriftedRows rows,
        CancellationToken cancellationToken)
    {
        await using var select = new NpgsqlCommand($"""
            SELECT ve.layer_id, ve.objectid, ve.operation, (f.objectid IS NOT NULL) AS default_exists,
                   ve.base_attributes::text, f.attributes::text, ve.attributes::text,
                   ST_AsText(ve.base_geometry), ST_AsText(f.geometry), ST_AsText(ve.geometry),
                   ST_AsEWKB(ve.base_geometry), ST_AsEWKB(f.geometry)
            FROM honua.version_edits ve
            LEFT JOIN {DatabaseSchema.GetFeaturesTableName(_schemaName)} f
              ON f.layer_id = ve.layer_id AND f.objectid = ve.objectid
            JOIN unnest(@layers::int[], @oids::bigint[]) AS drifted(layer_id, objectid)
              ON drifted.layer_id = ve.layer_id AND drifted.objectid = ve.objectid
            WHERE ve.version_id = @version
            """, scope.Connection, scope.Transaction);
        select.Parameters.AddWithValue("version", rows.VersionId);
        select.Parameters.Add(new NpgsqlParameter("layers", NpgsqlDbType.Array | NpgsqlDbType.Integer)
        {
            Value = rows.Keys.Select(static key => key.LayerId).ToArray(),
        });
        select.Parameters.Add(new NpgsqlParameter("oids", NpgsqlDbType.Array | NpgsqlDbType.Bigint)
        {
            Value = rows.Keys.Select(static key => key.ObjectId).ToArray(),
        });

        var conflicts = new List<OverlapConflict>(rows.Keys.Count);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            conflicts.Add(ClassifyDriftConflict(DriftRow.Read(reader)));
        }

        return conflicts;
    }

    private static async Task InsertPendingConflictAsync(
        NpgsqlTransaction transaction,
        (Guid VersionId, VersionReconcileConflict Conflict) pending,
        CancellationToken cancellationToken)
    {
        var conflict = pending.Conflict;
        await using var insert = new NpgsqlCommand("""
            INSERT INTO honua.version_conflicts
                (version_id, layer_id, objectid, conflict_type, status,
                 base_attributes, default_attributes, version_attributes,
                 base_geometry_wkt, default_geometry_wkt, version_geometry_wkt, field_diffs)
            SELECT @version, @layer, @objectid, @type, 0,
                   @base_attrs::jsonb, @default_attrs::jsonb, @version_attrs::jsonb,
                   @base_geom, @default_geom, @version_geom, @field_diffs::jsonb
            WHERE NOT EXISTS (
                SELECT 1 FROM honua.version_conflicts known
                WHERE known.version_id = @version
                  AND known.layer_id = @layer
                  AND known.objectid = @objectid
                  AND known.status = 0)
            """, transaction.Connection, transaction);
        insert.Parameters.AddWithValue("version", pending.VersionId);
        insert.Parameters.AddWithValue("layer", conflict.LayerId);
        insert.Parameters.AddWithValue("objectid", conflict.ObjectId);
        insert.Parameters.AddWithValue("type", (short)conflict.ConflictType);
        AddNullableText(insert, "base_attrs", conflict.BaseAttributesJson);
        AddNullableText(insert, "default_attrs", conflict.DefaultAttributesJson);
        AddNullableText(insert, "version_attrs", conflict.VersionAttributesJson);
        AddNullableText(insert, "base_geom", conflict.BaseGeometryWkt);
        AddNullableText(insert, "default_geom", conflict.DefaultGeometryWkt);
        AddNullableText(insert, "version_geom", conflict.VersionGeometryWkt);
        AddNullableText(insert, "field_diffs", conflict.FieldDiffs.IsDefaultOrEmpty
            ? null
            : JsonSerializer.Serialize(conflict.FieldDiffs.ToArray(), VersionConflictJson.FieldDiffArray));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddNullableText(NpgsqlCommand command, string name, string? value)
        => command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });
}
