// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    // Rows a publish copied under its reserved layer id before the catalog named that id.
    private sealed record UnpublishedLayerRows
    {
        public required string ConnectionString { get; init; }

        public required int LayerId { get; init; }

        public string? ManagedFeaturesSchema { get; init; }

        public ManagedGlobalIdIndex? GlobalIdIndex { get; init; }

        public (string Schema, string ViewName)? GeometryFamilyView { get; init; }
    }

    // Runs on its own connection, because the publish connection may be broken or cancelled. A catalog commit whose
    // outcome was unknown may have succeeded, so rows stay whenever a layer row names the id. The rows' change-log
    // entries go with them, and the removal itself writes none.
    private async Task DiscardUnpublishedRowsAsync(UnpublishedLayerRows rows)
    {
        try
        {
            await using var connection = new NpgsqlConnection(rows.ConnectionString);
            await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
            if (await LayerRowExistsAsync(transaction, rows.LayerId).ConfigureAwait(false))
            {
                return;
            }

            await SkipChangeLogForSnapshotLoadAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            var featuresTable = await PrepareSnapshotTargetAsync(transaction, rows.ManagedFeaturesSchema, CancellationToken.None)
                .ConfigureAwait(false);
            await using (var delete = new NpgsqlCommand($"DELETE FROM {featuresTable} WHERE layer_id = @layerId;", connection, transaction))
            {
                delete.CommandTimeout = 0;
                delete.Parameters.AddWithValue("@layerId", rows.LayerId);
                await delete.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await DeleteChangeLogAsync(transaction, rows.LayerId).ConfigureAwait(false);
            if (rows.GlobalIdIndex is { } index)
            {
                await DropGlobalIdIndexAsync(transaction, index).ConfigureAwait(false);
            }

            if (rows.GeometryFamilyView is { } view)
            {
                await DropUnusedGeometryFamilyViewAsync(transaction, view).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.UnpublishedRowsNotDiscarded(_logger, rows.LayerId, exception);
        }
    }

    private async Task<bool> LayerRowExistsAsync(NpgsqlTransaction transaction, int layerId)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM {LayersTable} WHERE layer_id = @layerId);", transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is true;
    }

    private async Task DeleteChangeLogAsync(NpgsqlTransaction transaction, int layerId)
    {
        var changeLog = SchemaSearchPath.QualifyTable("feature_changes", MetadataSchemaName);
        await using (var exists = new NpgsqlCommand("SELECT to_regclass(@changeLog) IS NOT NULL;", transaction.Connection, transaction))
        {
            exists.Parameters.AddWithValue("@changeLog", changeLog);
            if (await exists.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not true)
            {
                return;
            }
        }

        await using var delete = new NpgsqlCommand($"DELETE FROM {changeLog} WHERE layer_id = @layerId;", transaction.Connection, transaction);
        delete.CommandTimeout = 0;
        delete.Parameters.AddWithValue("@layerId", layerId);
        await delete.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // A failed single-type publish created its view in the committed copy; it goes unless a Layer publishes it.
    private async Task DropUnusedGeometryFamilyViewAsync(NpgsqlTransaction transaction, (string Schema, string ViewName) view)
    {
        await using (var used = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM {LayersTable} WHERE table_schema = @schema AND table_name = @view);",
            transaction.Connection,
            transaction))
        {
            used.Parameters.AddWithValue("@schema", view.Schema);
            used.Parameters.AddWithValue("@view", view.ViewName);
            if (await used.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is true)
            {
                return;
            }
        }

        await using var name = new NpgsqlCommand("""
            SELECT c.oid::regclass::text
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @view AND c.relkind = 'v';
            """, transaction.Connection, transaction);
        name.Parameters.AddWithValue("@schema", view.Schema);
        name.Parameters.AddWithValue("@view", view.ViewName);
        await DropRelationAsync(transaction, "DROP VIEW", await name.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) as string)
            .ConfigureAwait(false);
    }

    private static async Task DropGlobalIdIndexAsync(NpgsqlTransaction transaction, ManagedGlobalIdIndex index)
    {
        await using var name = new NpgsqlCommand("""
            SELECT c.oid::regclass::text
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind = 'i'
              AND c.relname = 'idx_features_gid_' || md5(@layerId::text || ':' || @field);
            """, transaction.Connection, transaction);
        name.Parameters.AddWithValue("@schema", index.FeaturesSchema);
        name.Parameters.AddWithValue("@layerId", index.LayerId);
        name.Parameters.AddWithValue("@field", index.Field);
        await DropRelationAsync(transaction, "DROP INDEX", await name.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) as string)
            .ConfigureAwait(false);
    }

    // The relation's name comes back from the catalog already quoted by regclass, so only the catalog names it.
    private static async Task DropRelationAsync(NpgsqlTransaction transaction, string dropStatement, string? catalogName)
    {
        if (catalogName is null)
        {
            return;
        }

        await using var drop = new NpgsqlCommand($"{dropStatement} {catalogName} RESTRICT;", transaction.Connection, transaction);
        await drop.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
