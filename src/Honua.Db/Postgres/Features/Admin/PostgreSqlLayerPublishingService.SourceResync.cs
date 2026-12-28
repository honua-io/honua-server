// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A refresh brings a source-backed layer's published fields back in line with its table: a published column the
// table lacks is removed and a column whose type moved to another family takes its new type, before the widened
// and added columns are followed. Columns the caller names are published first.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record PublishedField(string Name, string SourceColumn, MetadataV2FieldType Type);

    private sealed record PublishedFieldDrift(SourceRefresh Refresh, IReadOnlyList<string> Removed, IReadOnlyList<RetypedField> Retyped)
    {
        public int LayerId => Refresh.Layers[0].LayerId;
    }

    private async Task<MaterializedFeatureRefreshResult?> RefreshSourceLayerAsync(
        SourceRefresh refresh, IReadOnlyList<string> columnsToPublish, CancellationToken cancellationToken)
    {
        await PublishRequestedSourceColumnsAsync(refresh, columnsToPublish, cancellationToken).ConfigureAwait(false);
        await ResyncPublishedFieldsAsync(refresh, cancellationToken).ConfigureAwait(false);
        await FollowSourceColumnChangesAsync(refresh, cancellationToken).ConfigureAwait(false);
        var layer = refresh.Layers[0];
        var current = await ResolveMaterializeRefreshMetadataByIdAsync(refresh, layer.LayerId, cancellationToken)
            .ConfigureAwait(false) ?? layer;
        return await RebuildLayerSnapshotAsync(refresh, current, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ResyncPublishedFieldsAsync(SourceRefresh refresh, CancellationToken cancellationToken)
    {
        var table = await RequireSourceTableAsync(refresh, cancellationToken).ConfigureAwait(false);
        await using var databases = await OpenPublicationDatabasesAsync(refresh.ConnectionString, refresh.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await databases.Catalog.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var published = await ReadPublishedFieldsAsync(transaction, refresh, cancellationToken).ConfigureAwait(false);
        var drift = DiffPublishedFields(refresh, published, table);
        await ApplyPublishedFieldDriftAsync(transaction, drift, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TableInfo> RequireSourceTableAsync(SourceRefresh refresh, CancellationToken cancellationToken)
    {
        var layer = refresh.Layers[0];
        var table = string.IsNullOrWhiteSpace(layer.GeometryColumn)
            ? await ResolveTableInfoForValidationAsync(refresh.ConnectionString, layer.Schema, layer.Table, cancellationToken)
                .ConfigureAwait(false)
            : await ResolveTableInfoAsync(refresh.ConnectionString, layer.Schema, layer.Table, cancellationToken)
                .ConfigureAwait(false);
        return table ?? throw new LayerPublishingException(
            LayerPublishingErrorKind.Validation,
            $"Layer '{layer.LayerName}' cannot be refreshed: its source table '{layer.Schema}.{layer.Table}' no longer exists "
                + (string.IsNullOrWhiteSpace(layer.GeometryColumn)
                    ? ". Restore the table or delete the layer."
                    : "or has no geometry column. Restore the table or delete the layer."));
    }

    private async Task<List<PublishedField>> ReadPublishedFieldsAsync(
        NpgsqlTransaction transaction, SourceRefresh refresh, CancellationToken cancellationToken)
    {
        var layerId = refresh.Layers[0].LayerId;
        var sourceColumns = await ReadSourceColumnsAsync(refresh.Source, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"SELECT field_name, field_type FROM {LayerFieldsTable} WHERE layer_id = @layerId", transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        var fields = new List<PublishedField>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (Enum.TryParse<MetadataV2FieldType>(reader.GetString(1), ignoreCase: true, out var type)
                && type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            {
                fields.Add(new PublishedField(name, sourceColumns.GetValueOrDefault(name) ?? name, type));
            }
        }

        return fields;
    }

    // The key and geometry columns are never dropped from a publication here; reading the layer needs both.
    private static PublishedFieldDrift DiffPublishedFields(
        SourceRefresh refresh, IReadOnlyList<PublishedField> published, TableInfo table)
    {
        var layer = refresh.Layers[0];
        var columns = table.Columns.ToDictionary(column => column.Name, column => column.DataType, StringComparer.Ordinal);
        var attributes = published
            .Where(field => !string.Equals(field.SourceColumn, layer.PrimaryKeyColumn, StringComparison.Ordinal)
                && !string.Equals(field.SourceColumn, layer.GeometryColumn, StringComparison.Ordinal))
            .ToList();
        return new PublishedFieldDrift(
            refresh,
            [.. attributes.Where(field => !columns.ContainsKey(field.SourceColumn)).Select(field => field.Name)],
            [.. attributes
                .Where(field => columns.TryGetValue(field.SourceColumn, out var dataType)
                    && PublishFieldTypePolicy.ChangesTypeFamily(field.Type, dataType))
                .Select(field => new RetypedField(
                    layer.LayerId, field.Name, PublishFieldTypePolicy.MapPostgresType(columns[field.SourceColumn])))]);
    }

    private async Task ApplyPublishedFieldDriftAsync(
        NpgsqlTransaction transaction, PublishedFieldDrift drift, CancellationToken cancellationToken)
    {
        var settings = await ReadFieldSettingsAsync(transaction, [drift.LayerId], cancellationToken).ConfigureAwait(false);
        await using (var removal = new NpgsqlCommand(
            $"DELETE FROM {LayerFieldsTable} WHERE layer_id = @layerId AND field_name = ANY(@removed)",
            transaction.Connection,
            transaction))
        {
            removal.Parameters.AddWithValue("@layerId", drift.LayerId);
            removal.Parameters.AddWithValue("@removed", drift.Removed.ToArray());
            await removal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var field in drift.Retyped)
        {
            await UpdateFieldTypeAsync(transaction, field, cancellationToken).ConfigureAwait(false);
        }

        var change = drift.Removed.Count == 0 && drift.Retyped.Count == 0
            ? null
            : new LayerFieldsChange(drift.Refresh, new HashSet<int> { drift.LayerId }, (layerId, fields) => WithoutDriftedFields(fields, drift, layerId))
            {
                Settings = settings,
            };
        await CommitLayerFieldsChangeAsync(transaction, change, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<MetadataV2Field> WithoutDriftedFields(
        IReadOnlyList<MetadataV2Field> fields, PublishedFieldDrift drift, int layerId)
        => [.. WithRetypedFields(fields, drift.Retyped, layerId)
            .Where(field => !drift.Removed.Contains(field.Name, StringComparer.Ordinal))];
}
