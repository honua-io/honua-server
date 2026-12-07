// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Studio;

internal sealed partial class PostgresStudioPackageStore
{
    public async Task<bool> DeleteContentItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var transactionCompleted = false;
        try
        {
            var deleted = await DeleteWithinTransactionAsync(transaction, itemId, cancellationToken).ConfigureAwait(false);
            if (!deleted)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                transactionCompleted = true;
                return false;
            }

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            transactionCompleted = true;
            return true;
        }
        catch
        {
            if (!transactionCompleted && transaction.Connection is not null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            throw;
        }
    }

    private async Task<bool> DeleteWithinTransactionAsync(
        NpgsqlTransaction transaction,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var target = await LockContentItemForDeletionAsync(transaction, itemId, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return false;
        }

        var references = await FindReferencingContentItemsAsync(
            transaction, target.Value, cancellationToken).ConfigureAwait(false);
        if (references.Count > 0)
        {
            throw new StudioContentItemInUseException(references);
        }

        await using var deleteCommand = new NpgsqlCommand(
            $"DELETE FROM {_itemsTable} WHERE item_id = @item_id", transaction.Connection!, transaction);
        deleteCommand.Parameters.AddWithValue("@item_id", itemId);
        return await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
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
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string packageKey
            ? new StudioItemDeletionTarget(itemId, packageKey)
            : null;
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
}
