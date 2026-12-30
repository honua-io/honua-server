// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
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

        public required string FeaturesSchema { get; init; }

        public string FeaturesTable
            => $"{SqlIdentifier.QuoteIdentifier(FeaturesSchema)}.{SqlIdentifier.QuoteIdentifier(ManagedFeaturesTableName)}";

        public ManagedGlobalIdIndex? GlobalIdIndex { get; init; }

        public (string Schema, string ViewName)? GeometryFamilyView { get; init; }
    }

    private async Task<string> ResolveCopySchemaAsync(
        NpgsqlTransaction transaction, PublishedLayerStorage storage, CancellationToken cancellationToken)
        => storage.IsManagedStore
            ? storage.Schema
            : await ResolveCanonicalFeaturesSchemaAsync(transaction.Connection!, transaction, cancellationToken).ConfigureAwait(false);

    // Bounds cleanup when the publish connection failed or was cancelled, without aborting immediately
    // on an already-cancelled publish token.
    private readonly record struct CleanupCommandContext(
        NpgsqlTransaction Transaction,
        int CommandTimeoutSeconds,
        CancellationToken CancellationToken)
    {
        public NpgsqlConnection Connection => Transaction.Connection!;
    }

    internal static int ResolveCleanupCommandTimeoutSeconds(int budgetSeconds)
        => Math.Max(budgetSeconds, 1) + SnapshotCommandTimeoutGraceSeconds;

    // Runs on its own connection, because the publish connection may be broken or cancelled. A catalog commit whose
    // outcome was unknown may have succeeded, so rows stay whenever a layer row names the id. The rows' change-log
    // entries go with them, and the removal itself writes none.
    private async Task DiscardUnpublishedRowsAsync(UnpublishedLayerRows rows)
    {
        var budgetSeconds = Math.Max(MaterializationTimeoutSeconds, 1);
        var commandTimeout = ResolveCleanupCommandTimeoutSeconds(budgetSeconds);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(budgetSeconds));
        try
        {
            await using var connection = new NpgsqlConnection(rows.ConnectionString);
            await connection.OpenAsync(budget.Token).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(budget.Token).ConfigureAwait(false);
            var cleanup = new CleanupCommandContext(transaction, commandTimeout, budget.Token);
            await SetCleanupStatementTimeoutAsync(cleanup).ConfigureAwait(false);
            if (await LayerRowExistsAsync(cleanup, rows.LayerId).ConfigureAwait(false))
            {
                return;
            }

            await SkipChangeLogForSnapshotLoadAsync(transaction, cleanup.CancellationToken).ConfigureAwait(false);
            await DeleteLayerRowsAsync(cleanup, rows.FeaturesTable, rows.LayerId).ConfigureAwait(false);
            await DeleteChangeLogAsync(cleanup, rows.LayerId).ConfigureAwait(false);
            await DeleteLayerRowsAsync(cleanup, UnpublishedCopiesTable, rows.LayerId).ConfigureAwait(false);
            await DropUnpublishedArtifactsAsync(cleanup, rows).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(cleanup.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.UnpublishedRowsNotDiscarded(_logger, rows.LayerId, exception);
        }
    }

    private static async Task SetCleanupStatementTimeoutAsync(CleanupCommandContext cleanup)
    {
        await using var serverTimeout = new NpgsqlCommand(
            "SELECT set_config('statement_timeout', @timeout, true)", cleanup.Connection, cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        };
        serverTimeout.Parameters.AddWithValue("timeout",
            FormattableString.Invariant($"{cleanup.CommandTimeoutSeconds}s"));
        await serverTimeout.ExecuteScalarAsync(cleanup.CancellationToken).ConfigureAwait(false);
    }

    private static async Task DeleteLayerRowsAsync(CleanupCommandContext cleanup, string table, int layerId)
    {
        await using var delete = new NpgsqlCommand(
            $"DELETE FROM {table} WHERE layer_id = @layerId;", cleanup.Connection, cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        };
        delete.Parameters.AddWithValue("@layerId", layerId);
        await delete.ExecuteNonQueryAsync(cleanup.CancellationToken).ConfigureAwait(false);
    }

    private async Task DropUnpublishedArtifactsAsync(CleanupCommandContext cleanup, UnpublishedLayerRows rows)
    {
        // Another publish of the view holds this lock before it writes to the features table, and dropping the index
        // locks that table. Taking the locks in the same order keeps the two from waiting for each other.
        if (rows.GeometryFamilyView is { } publishedView)
        {
            await AcquireLayerPublishLockAsync(
                cleanup.Connection, cleanup.Transaction, publishedView.Schema, publishedView.ViewName, cleanup.CancellationToken)
                .ConfigureAwait(false);
        }

        if (rows.GlobalIdIndex is { } index)
        {
            await DropGlobalIdIndexAsync(cleanup, index).ConfigureAwait(false);
        }

        if (rows.GeometryFamilyView is { } view)
        {
            await DropUnusedGeometryFamilyViewAsync(cleanup, view).ConfigureAwait(false);
        }
    }

    private async Task<bool> LayerRowExistsAsync(CleanupCommandContext cleanup, int layerId)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM {LayersTable} WHERE layer_id = @layerId);", cleanup.Connection, cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        };
        command.Parameters.AddWithValue("@layerId", layerId);
        return await command.ExecuteScalarAsync(cleanup.CancellationToken).ConfigureAwait(false) is true;
    }

    private async Task DeleteChangeLogAsync(CleanupCommandContext cleanup, int layerId)
    {
        var changeLog = SchemaSearchPath.QualifyTable("feature_changes", MetadataSchemaName);
        await using (var exists = new NpgsqlCommand("SELECT to_regclass(@changeLog) IS NOT NULL;", cleanup.Connection, cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        })
        {
            exists.Parameters.AddWithValue("@changeLog", changeLog);
            if (await exists.ExecuteScalarAsync(cleanup.CancellationToken).ConfigureAwait(false) is not true)
            {
                return;
            }
        }

        await DeleteLayerRowsAsync(cleanup, changeLog, layerId).ConfigureAwait(false);
    }

    // A failed single-type publish created its view in the committed copy; it goes unless a Layer publishes it or
    // another publish has copied its rows and is about to. The caller holds the publish lock, which keeps that answer true until the drop.
    private async Task DropUnusedGeometryFamilyViewAsync(CleanupCommandContext cleanup, (string Schema, string ViewName) view)
    {
        await using (var used = new NpgsqlCommand(
            $"""
            SELECT EXISTS (SELECT 1 FROM {LayersTable} WHERE table_schema = @schema AND table_name = @view)
                OR EXISTS (SELECT 1 FROM {UnpublishedCopiesTable} WHERE view_schema = @schema AND view_name = @view);
            """,
            cleanup.Connection,
            cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        })
        {
            used.Parameters.AddWithValue("@schema", view.Schema);
            used.Parameters.AddWithValue("@view", view.ViewName);
            if (await used.ExecuteScalarAsync(cleanup.CancellationToken).ConfigureAwait(false) is true)
            {
                return;
            }
        }

        await using var name = new NpgsqlCommand("""
            SELECT c.oid::regclass::text
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @view AND c.relkind = 'v';
            """, cleanup.Connection, cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        };
        name.Parameters.AddWithValue("@schema", view.Schema);
        name.Parameters.AddWithValue("@view", view.ViewName);
        await DropRelationAsync(cleanup, "DROP VIEW", await name.ExecuteScalarAsync(cleanup.CancellationToken).ConfigureAwait(false) as string)
            .ConfigureAwait(false);
    }

    private static async Task DropGlobalIdIndexAsync(CleanupCommandContext cleanup, ManagedGlobalIdIndex index)
    {
        await using var name = new NpgsqlCommand("""
            SELECT c.oid::regclass::text
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind = 'i'
              AND c.relname = 'idx_features_gid_' || md5(@layerId::text || ':' || @field);
            """, cleanup.Connection, cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        };
        name.Parameters.AddWithValue("@schema", index.FeaturesSchema);
        name.Parameters.AddWithValue("@layerId", index.LayerId);
        name.Parameters.AddWithValue("@field", index.Field);
        await DropRelationAsync(cleanup, "DROP INDEX", await name.ExecuteScalarAsync(cleanup.CancellationToken).ConfigureAwait(false) as string)
            .ConfigureAwait(false);
    }

    // The relation's name comes back from the catalog already quoted by regclass, so only the catalog names it.
    private static async Task DropRelationAsync(CleanupCommandContext cleanup, string dropStatement, string? catalogName)
    {
        if (catalogName is null)
        {
            return;
        }

        await using var drop = new NpgsqlCommand($"{dropStatement} {catalogName} RESTRICT;", cleanup.Connection, cleanup.Transaction)
        {
            CommandTimeout = cleanup.CommandTimeoutSeconds
        };
        await drop.ExecuteNonQueryAsync(cleanup.CancellationToken).ConfigureAwait(false);
    }
}
