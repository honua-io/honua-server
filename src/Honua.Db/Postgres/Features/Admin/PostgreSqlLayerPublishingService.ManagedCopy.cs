// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record ManagedLayerRows(string FeaturesSchema, int LayerId, string GeometryType);

    // A managed copy stores invalid rows repaired, and a repair can split one polygon or line into several parts,
    // so a copy of a single-part polygon or line source publishes the multi type, as an imported table does.
    internal static string ManagedCopyGeometryType(string geometryType) => geometryType switch
    {
        "Polygon" => "MultiPolygon",
        "LineString" => "MultiLineString",
        _ => geometryType
    };

    internal static string QualifyManagedFeaturesTable(string featuresSchema)
        => $"{SchemaSearchPath.ValidateAndQuote(featuresSchema)}.{SqlIdentifier.QuoteIdentifier(ManagedFeaturesTableName)}";

    // Every row of a multi-type copy is stored as that type, so strict readers of any export see one type. A repair
    // that left another family, such as a line collapsed to a point, keeps only the parts of the published family.
    private static async Task NormalizeManagedRowsToMultiAsync(
        NpgsqlTransaction transaction, ManagedLayerRows rows, CancellationToken cancellationToken)
    {
        var (multiType, family) = rows.GeometryType switch
        {
            "MultiPolygon" => ("ST_MultiPolygon", 3),
            "MultiLineString" => ("ST_MultiLineString", 2),
            "MultiPoint" => ("ST_MultiPoint", 1),
            _ => (null, 0)
        };
        if (multiType is null)
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            $"""
            UPDATE {QualifyManagedFeaturesTable(rows.FeaturesSchema)}
            SET geometry = ST_Multi(ST_CollectionExtract(geometry, @family))
            WHERE layer_id = @layerId AND ST_GeometryType(geometry) <> @multiType
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("layerId", rows.LayerId);
        command.Parameters.AddWithValue("family", family);
        command.Parameters.AddWithValue("multiType", multiType);
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record ManagedCopyTargetIdentity(string? Host, int Port, string Database, string Schema, long ObjectId);

    private async Task<ManagedCopyTargetIdentity> ReadManagedCopyTargetAsync(CancellationToken cancellationToken)
    {
        if (_managedConnectionProvider is null)
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                "The managed feature store is not configured for editable publication.");
        }
        // Capture and release the managed lease before publication holds its source connection.
        await using var managed = await _managedConnectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var target = managed.Connection;
        var identity = await ReadManagedStoreIdentityAsync(target, ResolveManagedStoreTableName(), cancellationToken).ConfigureAwait(false);
        return new ManagedCopyTargetIdentity(target.Host, target.Port, target.Database, identity.Schema, identity.ObjectId);
    }

    private static async Task<string> ValidateManagedCopyTargetAsync(
        NpgsqlConnection source, ManagedCopyTargetIdentity target, CancellationToken cancellationToken)
    {
        if (!string.Equals(source.Host, target.Host, StringComparison.OrdinalIgnoreCase) ||
            source.Port != target.Port || !string.Equals(source.Database, target.Database, StringComparison.Ordinal))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                "An editable copy must use the configured managed database host, port and database. Import remote data into that database first.");
        }

        var expectedTable = SchemaSearchPath.QualifyTable(ManagedFeaturesTableName, target.Schema);
        var sourceStore = await ReadManagedStoreIdentityAsync(source, expectedTable, cancellationToken).ConfigureAwait(false);
        if (sourceStore != (target.Schema, target.ObjectId))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                "The publication connection must reach the same features table as the managed writer.");
        }
        return target.Schema;
    }

    private static async Task<(string Schema, long ObjectId)> ReadManagedStoreIdentityAsync(
        NpgsqlConnection connection, string tableName, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT namespace.nspname, relation.oid::bigint
            FROM pg_class AS relation
            JOIN pg_namespace AS namespace ON namespace.oid = relation.relnamespace
            WHERE relation.oid = to_regclass(@table);
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@table", tableName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                "The managed features table is unavailable on the publication connection.");
        }
        return (reader.GetString(0), reader.GetInt64(1));
    }

    // Keep the source key as the source identity. The public primary id is the store's physical objectid, which every
    // reader projects, so the attribute document holds no copy.
    private static async Task KeepManagedCopySourceIdentityAsync(
        NpgsqlTransaction transaction,
        (ManagedLayerRows Rows, string SourceKey) copy,
        CancellationToken cancellationToken)
    {
        var rows = copy.Rows;
        var featuresTable = QualifyManagedFeaturesTable(rows.FeaturesSchema);
        var sql = $$"""
            UPDATE {{featuresTable}}
            SET attributes = (COALESCE(attributes, '{}'::jsonb) - @primaryKey::text)
                || jsonb_build_object(@sourceIdentity::text, attributes->@primaryKey::text)
            WHERE layer_id = @layerId;
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@layerId", rows.LayerId);
        command.Parameters.AddWithValue("@sourceIdentity", ManagedSourceIdField);
        command.Parameters.AddWithValue("@primaryKey", copy.SourceKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PointLayerAtManagedCopyAsync(
        NpgsqlTransaction transaction,
        ManagedLayerRows rows,
        int srid,
        CancellationToken cancellationToken)
    {
        var sql = $$"""
            UPDATE {{LayersTable}}
            SET table_schema = @schema, table_name = 'features',
                primary_key_column = 'objectid', geometry_column = 'geometry',
                storage_srid = @srid,
                storage_options = COALESCE(storage_options, '{}'::jsonb)
                    || '{"sourceBacked":"false","managedCopy":"true","managedStore":"true","attributesColumn":"attributes","layerDiscriminatorColumn":"layer_id"}'::jsonb
            WHERE layer_id = @layerId;
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerId", rows.LayerId);
        command.Parameters.AddWithValue("@schema", rows.FeaturesSchema);
        command.Parameters.AddWithValue("@srid", srid);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
