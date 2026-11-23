// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Styling.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Styling;

internal sealed partial class PostgresStyleCatalog
{
    public Task<StyleCatalogRecord?> AssociatePrimaryLayerAsync(int layerId, string styleId, CancellationToken cancellationToken = default)
        => AssociateAndReadAsync((layerId, styleId, 0), cancellationToken);

    private async Task<StyleCatalogRecord?> AssociateAndReadAsync(
        (int LayerId, string StyleId, int Ordinal) reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.StyleId);
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var database = (connection, transaction);
        // Serialize promotions even when this layer has no associations yet.
        if (!await LockLayerAsync(database, reference.LayerId, cancellationToken).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        // Hold the style revision until the association commits, so the operation
        // records the metadata of the revision actually bound by this transaction.
        var preset = await ReadLockedStyleAsync(database, reference.StyleId, cancellationToken).ConfigureAwait(false);
        if (preset is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        await UpsertAssociationAsync(database, reference, cancellationToken).ConfigureAwait(false);
        if (reference.Ordinal == 0)
        {
            await DemoteOtherPrimaryAsync(database, reference, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return preset;
    }

    private async Task<bool> LockLayerAsync(
        (NpgsqlConnection Connection, NpgsqlTransaction Transaction) database, int layerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT layer_id FROM {_layersTable} WHERE layer_id = @layerId FOR UPDATE", database.Connection, database.Transaction);
        _ = command.Parameters.AddWithValue("@layerId", layerId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task<StyleCatalogRecord?> ReadLockedStyleAsync(
        (NpgsqlConnection Connection, NpgsqlTransaction Transaction) database, string styleId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {SelectColumns} FROM {_stylesTable} WHERE style_id = @styleId FOR UPDATE", database.Connection, database.Transaction);
        _ = command.Parameters.AddWithValue("@styleId", styleId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadStyle(reader) : null;
    }

    private async Task UpsertAssociationAsync(
        (NpgsqlConnection Connection, NpgsqlTransaction Transaction) database,
        (int LayerId, string StyleId, int Ordinal) reference, CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {_refsTable} (layer_id, style_id, ordinal)
            VALUES (@layerId, @styleId, @ordinal)
            ON CONFLICT (layer_id, style_id) DO UPDATE SET ordinal = EXCLUDED.ordinal
            """;
        await using var command = new NpgsqlCommand(sql, database.Connection, database.Transaction);
        _ = command.Parameters.AddWithValue("@layerId", reference.LayerId);
        _ = command.Parameters.AddWithValue("@styleId", reference.StyleId);
        _ = command.Parameters.AddWithValue("@ordinal", reference.Ordinal);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task DemoteOtherPrimaryAsync(
        (NpgsqlConnection Connection, NpgsqlTransaction Transaction) database,
        (int LayerId, string StyleId, int Ordinal) reference, CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH last_alternate AS (
                SELECT COALESCE(MAX(ordinal), 0) AS ordinal
                FROM {_refsTable}
                WHERE layer_id = @layerId
            ), demoted AS (
                SELECT style_id,
                    (SELECT ordinal FROM last_alternate) + ROW_NUMBER() OVER (ORDER BY style_id)::integer AS new_ordinal
                FROM {_refsTable}
                WHERE layer_id = @layerId AND style_id <> @styleId AND ordinal = 0
            )
            UPDATE {_refsTable} AS refs
            SET ordinal = demoted.new_ordinal
            FROM demoted
            WHERE refs.layer_id = @layerId AND refs.style_id = demoted.style_id
            """;
        await using var command = new NpgsqlCommand(sql, database.Connection, database.Transaction);
        _ = command.Parameters.AddWithValue("@layerId", reference.LayerId);
        _ = command.Parameters.AddWithValue("@styleId", reference.StyleId);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
