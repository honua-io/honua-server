// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Metadata;

internal sealed partial class PostgresMetadataV2GraphStore
{
    public const int MaxFieldHistoryLimit = 500;

    public async Task<IReadOnlyList<MetadataFieldHistoryEntry>> GetItemHistoryAsync(
        MetadataFieldHistoryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.ItemKind) || string.IsNullOrWhiteSpace(query.ItemId))
        {
            return [];
        }

        var limit = Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, MaxFieldHistoryLimit);
        var sql = $"""
            SELECT id, revision, item_kind, item_id, field_path,
                   old_value::text, new_value::text, actor, changed_at
            FROM {_fieldHistoryTable}
            WHERE environment = @environment
              AND item_kind = @item_kind
              AND item_id = @item_id
            ORDER BY id DESC
            LIMIT @limit
            """;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await VerifySchemaFloorAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@environment", _environment);
        command.Parameters.AddWithValue("@item_kind", query.ItemKind);
        command.Parameters.AddWithValue("@item_id", query.ItemId);
        command.Parameters.AddWithValue("@limit", limit);

        var entries = new List<MetadataFieldHistoryEntry>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add(new MetadataFieldHistoryEntry(
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetFieldValue<string[]>(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7),
                    reader.GetFieldValue<DateTimeOffset>(8)));
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];
        }

        return entries;
    }

    private async Task ApplyTransactionActorAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var actor = _actorAccessor?.GetCurrentActor();
        if (string.IsNullOrWhiteSpace(actor))
        {
            return;
        }

        const string sql = "SELECT set_config('honua.metadata_actor', @actor, true)";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@actor", actor.Trim());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
