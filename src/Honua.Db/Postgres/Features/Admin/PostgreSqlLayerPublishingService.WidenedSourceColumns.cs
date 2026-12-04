// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// An append can widen an imported column from whole numbers to decimal numbers. The layers published
// from that table then advertise the wider type, so clients do not round the new values.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record WidenedField(int LayerId, string FieldName, MetadataV2FieldType Type);

    private async Task FollowWidenedSourceColumnsAsync(
        string connectionString,
        IReadOnlyList<MaterializeRefreshMetadata> layers,
        CancellationToken cancellationToken)
    {
        int[] layerIds = [.. layers.Where(static layer => !layer.IsManagedStore).Select(static layer => layer.LayerId)];
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var widened = await ReadWidenedFieldsAsync(transaction, layerIds, cancellationToken).ConfigureAwait(false);
        if (widened.Count == 0)
        {
            return;
        }

        foreach (var field in widened)
        {
            await using var update = new NpgsqlCommand(
                $"UPDATE {LayerFieldsTable} SET field_type = @type WHERE layer_id = @layerId AND field_name = @fieldName",
                connection,
                transaction);
            update.Parameters.AddWithValue("@type", field.Type.ToString());
            update.Parameters.AddWithValue("@layerId", field.LayerId);
            update.Parameters.AddWithValue("@fieldName", field.FieldName);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = await RetryMetadataGraphConflictAsync(() => SyncWidenedFieldsIntoV2GraphAsync(
                widened, sharedMetadataTransaction, cancellationToken))
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<WidenedField>> ReadWidenedFieldsAsync(
        NpgsqlTransaction transaction,
        IReadOnlyCollection<int> layerIds,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT field.layer_id, field.field_name, field.field_type, source.data_type::text
            FROM {LayerFieldsTable} field
            INNER JOIN {LayersTable} layer ON layer.layer_id = field.layer_id
            INNER JOIN information_schema.columns source
                ON source.table_schema = layer.table_schema
               AND source.table_name = layer.table_name
               AND source.column_name = field.field_name
            WHERE field.layer_id = ANY(@layerIds);
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerIds", layerIds.ToArray());
        var widened = new List<WidenedField>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var current = PublishFieldTypePolicy.MapPostgresType(reader.GetString(3));
            if (IsWholeNumber(reader.GetString(2)) && current == MetadataV2FieldType.Double)
            {
                widened.Add(new WidenedField(reader.GetInt32(0), reader.GetString(1), current));
            }
        }

        return widened;
    }

    private static bool IsWholeNumber(string publishedType)
        => Enum.TryParse<MetadataV2FieldType>(publishedType, ignoreCase: true, out var type)
           && type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger;

    private async Task<MetadataV2GraphSnapshot?> SyncWidenedFieldsIntoV2GraphAsync(
        IReadOnlyList<WidenedField> widened,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var snapshot = await LoadExtentWriteBaseAsync(sharedMetadataTransaction, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return null;
        }

        var graph = snapshot.Graph;
        var resourceLayers = graph.StorageBindings
            .Where(binding => binding.StorageLayerId is { } layerId && widened.Any(field => field.LayerId == layerId))
            .GroupBy(binding => binding.ResourceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().StorageLayerId!.Value, StringComparer.Ordinal);
        if (resourceLayers.Count == 0)
        {
            return null;
        }

        var updated = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [.. graph.Resources.Select(resource => resourceLayers.TryGetValue(resource.Metadata.Id, out var layerId)
                ? resource with { SchemaFields = WithWidenedTypes(resource.SchemaFields, widened, layerId) }
                : resource)]
        };
        var mutation = await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updated, snapshot.Etag), sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        return mutation.PendingCommitSnapshot;
    }

    private static IReadOnlyList<MetadataV2Field> WithWidenedTypes(
        IReadOnlyList<MetadataV2Field> fields, IReadOnlyList<WidenedField> widened, int layerId)
        => [.. fields.Select(field => widened.FirstOrDefault(candidate => candidate.LayerId == layerId
                && string.Equals(candidate.FieldName, field.Name, StringComparison.OrdinalIgnoreCase)) is { } match
            ? field with { Type = match.Type }
            : field)];
}
