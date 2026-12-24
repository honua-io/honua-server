// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

// Field settings are stored in the metadata graph and beside the layer's fields. The settings of fields the source
// dropped are kept in the layer's storage options, in the transaction that drops or restores the field.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string RemovedFieldsOption = "removedFields";

    private async Task<Dictionary<int, PublishedFieldSettings>> ReadFieldSettingsAsync(
        NpgsqlTransaction transaction, IEnumerable<int> layerIds, CancellationToken cancellationToken)
    {
        var settings = new Dictionary<int, PublishedFieldSettings>();
        foreach (var layerId in layerIds.Distinct())
        {
            settings[layerId] = await ReadFieldSettingsAsync(transaction, layerId, cancellationToken).ConfigureAwait(false);
        }

        return settings;
    }

    private async Task<PublishedFieldSettings> ReadFieldSettingsAsync(
        NpgsqlTransaction transaction, int layerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT storage_options -> @option FROM {LayersTable} WHERE layer_id = @layerId", transaction.Connection, transaction);
        command.Parameters.AddWithValue("@option", RemovedFieldsOption);
        command.Parameters.AddWithValue("@layerId", layerId);
        var removed = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return new PublishedFieldSettings
        {
            Stored = await PostgresLayerFieldConfigurationStore.ReadAsync(
                FieldRowsOf(transaction, layerId), cancellationToken).ConfigureAwait(false),
            Removed = removed is string json
                ? JsonSerializer.Deserialize(json, MetadataV2JsonContext.Default.IReadOnlyListMetadataV2Field) ?? []
                : [],
        };
    }

    private LayerFieldRows FieldRowsOf(NpgsqlTransaction transaction, int layerId) => new(transaction, LayerFieldsTable, layerId);

    private async Task SaveFieldSettingsAsync(
        LayerFieldRows rows, CarriedFieldSettings carried, CancellationToken cancellationToken)
    {
        await PostgresLayerFieldConfigurationStore.WriteAsync(rows, carried.Updates, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            UPDATE {LayersTable}
            SET storage_options = CASE
                WHEN @removed IS NULL THEN storage_options - @option
                ELSE storage_options || jsonb_build_object(@option, @removed)
            END
            WHERE layer_id = @layerId
              AND storage_options -> @option IS DISTINCT FROM @removed;
            """, rows.Transaction.Connection, rows.Transaction);
        command.Parameters.AddWithValue("@layerId", rows.LayerId);
        command.Parameters.AddWithValue("@option", RemovedFieldsOption);
        command.Parameters.Add("@removed", NpgsqlDbType.Jsonb).Value = carried.Removed.Count == 0
            ? DBNull.Value
            : JsonSerializer.Serialize(carried.Removed, MetadataV2JsonContext.Default.IReadOnlyListMetadataV2Field);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
