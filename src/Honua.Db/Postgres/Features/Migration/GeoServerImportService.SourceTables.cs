// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoServerImportService
{
    private const string AmbiguousSourceTableCode = "geoserver-source-table-ambiguous";
    private const string NotAPlainTableCode = "geoserver-layer-not-a-plain-table";
    private const string TableMismatchCode = "geoserver-source-table-mismatch";
    private const string FeatureCopySchema = "honua_data";
    private const string HeldStepMessage = "The reviewed GeoServer migration plan requires operator review before this item can be applied.";
    private const string HeldLayerNote = "This run did not copy the table or change a layer already published for this item.";

    private sealed record LayerSourceTable(string LayerId, GeoServerFeatureTypeInfo? FeatureType, GeoServerDataStoreInfo Store)
    {
        // Null when the source table's name cannot be a table name in Honua's database.
        public LayerCatalogTarget? Table { get; init; }
    }

    // The import reads each layer's rows from the table of the same name in Honua's own database, so it can only
    // carry over a layer that serves one whole table and whose table name belongs to a single source database.
    private async Task<ILookup<string, MigrationManifestReviewItem>> ReviewLayerSourcesAsync(
        GeoServerServiceInfo serviceInfo,
        GeoServerLayerInfo[] layers,
        CancellationToken cancellationToken)
    {
        var sourceTables = ListSourceTables(serviceInfo);
        var ambiguousTables = sourceTables
            .Where(static source => source.Table is not null)
            .GroupBy(static source => source.Table!.Value)
            .Where(static group => group.Select(static source => DescribeStoreAddress(source.Store)).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .ToDictionary(static group => group.Key, static group => group.Select(static source => source.LayerId).ToArray());
        var reviewItems = new List<MigrationManifestReviewItem>();
        var requestedLayerIds = layers.Select(GetLayerId).ToHashSet(StringComparer.Ordinal);
        foreach (var source in sourceTables.Where(source => requestedLayerIds.Contains(source.LayerId)))
        {
            if (source.Table is { } table && ambiguousTables.TryGetValue(table, out var layerIds))
            {
                reviewItems.Add(CreateAmbiguousTableReview(source, table, layerIds));
            }

            if (DescribeUnsupportedSource(source) is { } reason)
            {
                reviewItems.Add(CreateNotAPlainTableReview(source, reason));
            }
            else if (await DescribeTableMismatchAsync(source, cancellationToken).ConfigureAwait(false) is { } mismatch)
            {
                reviewItems.Add(CreateTableMismatchReview(source, mismatch));
            }
        }

        return reviewItems.ToLookup(static item => item.SourceId, StringComparer.Ordinal);
    }

    private static List<LayerSourceTable> ListSourceTables(GeoServerServiceInfo serviceInfo)
    {
        var stores = serviceInfo.DataStores
            .Where(IsPostGisDataStore)
            .ToLookup(static store => GetStoreKey(store.WorkspaceName, store.Name), StringComparer.OrdinalIgnoreCase);
        var sourceTables = new List<LayerSourceTable>();
        foreach (var layer in serviceInfo.Layers.Where(static layer => !string.IsNullOrWhiteSpace(layer.DataStoreName)))
        {
            var candidates = stores[GetStoreKey(layer.WorkspaceName, layer.DataStoreName!)].ToArray();
            var store = candidates.FirstOrDefault(candidate => candidate.Name == layer.DataStoreName) ?? candidates.FirstOrDefault();
            if (store is not null)
            {
                sourceTables.Add(new LayerSourceTable(GetLayerId(layer), layer.FeatureType, store)
                {
                    Table = TryResolveCatalogTarget(layer, store, out var table, out _) ? table : null
                });
            }
        }

        return sourceTables;
    }

    private static string DescribeStoreAddress(GeoServerDataStoreInfo store)
    {
        var parameters = store.ConnectionParameters;
        if (TryGetStringParameter(parameters, "jndiReferenceName") is { } jndiName)
        {
            return $"JNDI {jndiName}";
        }

        return TryGetStringParameter(parameters, "host") is { } host && TryGetStringParameter(parameters, "database") is { } database
            ? $"{host.ToLowerInvariant()}:{TryGetStringParameter(parameters, "port") ?? "5432"}/{database}"
            : $"datastore {GetStoreKey(store.WorkspaceName, store.Name)}";
    }

    private static string? DescribeUnsupportedSource(LayerSourceTable source)
        => source.FeatureType switch
        {
            null => "its feature type could not be read from GeoServer, so what the layer serves is unknown",
            { AttributeNames.Length: 0 } => "GeoServer did not list its attributes, so what the layer serves is unknown",
            { IsSqlView: true } => "it is an SQL view, not a table",
            { HasRowFilter: true } => "it serves only the rows that match a filter",
            { ComputedAttributeNames: { Length: > 0 } computed } => $"it renames or computes attributes: {string.Join(", ", computed)}",
            _ => source.Table is null ? "its table name has characters that a table in Honua's database cannot have" : null
        };

    private static string DescribeHeldStep(MigrationApplyPlanStep step, ApplyStepScope scope)
        => string.Equals(step.Kind, "layer", StringComparison.Ordinal)
            ? string.Join(' ', [HeldStepMessage, .. scope.FilteredResources.SourceReview[step.SourceId].Select(static item => item.Reason), HeldLayerNote])
            : HeldStepMessage;

    private static MigrationManifestReviewItem CreateAmbiguousTableReview(LayerSourceTable source, LayerCatalogTarget table, string[] layerIds)
        => new()
        {
            SourceId = source.LayerId,
            Kind = "layer",
            Code = AmbiguousSourceTableCode,
            Severity = "manual-review",
            Reason = $"Table {table.Schema}.{table.Table} is used at different connection addresses ({string.Join(", ", layerIds.Order(StringComparer.Ordinal))}), so Honua cannot tell whose rows its own table of that name holds.",
            ManualSteps = [$"Load the table from {DescribeStoreAddress(source.Store)} into Honua's database under a name of its own and publish it."]
        };

    private static MigrationManifestReviewItem CreateNotAPlainTableReview(LayerSourceTable source, string reason)
        => new()
        {
            SourceId = source.LayerId,
            Kind = "layer",
            Code = NotAPlainTableCode,
            Severity = "manual-review",
            Reason = $"The layer cannot be imported as a whole table: {reason}.",
            ManualSteps = ["Create a table or view in Honua's database that holds exactly what the layer serves and publish it."]
        };

    private static MigrationManifestReviewItem CreateTableMismatchReview(LayerSourceTable source, string mismatch)
        => new()
        {
            SourceId = source.LayerId,
            Kind = "layer",
            Code = TableMismatchCode,
            Severity = "manual-review",
            Reason = mismatch,
            ManualSteps = ["Create a table or view in Honua's database that holds exactly what the layer serves and publish it."]
        };

    private async Task<string?> DescribeTableMismatchAsync(
        LayerSourceTable source,
        CancellationToken cancellationToken)
    {
        if (_catalogWriter is null)
        {
            return "The table's columns cannot be compared with the layer's attributes because the catalog writer is unavailable.";
        }

        var table = source.Table!.Value;
        try
        {
            var columns = await ReadTableColumnsAsync(table, cancellationToken).ConfigureAwait(false);
            if (columns is null)
            {
                return null;
            }

            if (DescribeColumnDifference(columns, source) is { } difference)
            {
                return $"Table {table.Schema}.{table.Table} in Honua's database {difference}.";
            }

            var copy = new LayerCatalogTarget(FeatureCopySchema, BuildFeatureCopyTargetTable(table, source.LayerId));
            var copiedColumns = await ReadTableColumnsAsync(copy, cancellationToken).ConfigureAwait(false);
            return copiedColumns is null || copiedColumns.Select(static column => column.Name).ToHashSet().SetEquals(columns.Select(static column => column.Name))
                ? null
                : $"The columns of {copy.Schema}.{copy.Table}, where an earlier import put this layer, differ from those of {table.Schema}.{table.Table}. To import the table again, unpublish the layer and drop {copy.Schema}.{copy.Table}; changes made there since are lost.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ApplyStepFailed(_logger, "table-columns", source.LayerId, ex);
            return $"The columns of table {table.Schema}.{table.Table} in Honua's database could not be read.";
        }
    }

    private static string DescribeRows(MigrationFeatureCopyOutcome? copy, LayerCatalogTarget source, string publishedTable)
    {
        var origin = $"The rows come from Honua's own table {source.Schema}.{source.Table}, matched by name; the source datastore's host and database were not checked.";
        return copy?.Status switch
        {
            MigrationFeatureCopyStatus.Copied => $"Copied {copy.RowCount} feature rows into {FeatureCopySchema}.{publishedTable}. {origin}",
            MigrationFeatureCopyStatus.AlreadyApplied =>
                $"Reused existing {FeatureCopySchema}.{publishedTable} ({copy.RowCount} feature rows present); an earlier run copied them and this run did not refresh them. {origin}",
            _ => origin
        };
    }

    private Task<MigrationTableColumn[]?> ReadTableColumnsAsync(LayerCatalogTarget table, CancellationToken cancellationToken)
        => _catalogWriter!.ReadTableColumnsAsync(_connectionProvider.GetConnectionString(), new(table.Schema, table.Table), cancellationToken);

    private static string? DescribeColumnDifference(MigrationTableColumn[] columns, LayerSourceTable source)
    {
        var featureType = source.FeatureType!;
        // Loading a table may rename its geometry column; a single one on each side is the same column.
        if (featureType.GeometryAttributeNames.Length == 1 && columns.Count(static column => column.IsGeometry) == 1)
        {
            columns = [.. columns.Select(column => column.IsGeometry ? column with { SourceName = featureType.GeometryAttributeNames[0] } : column)];
        }

        var attributeNames = featureType.AttributeNames;
        var missing = attributeNames.Where(attribute => !columns.Any(column => IsColumnOf(column, attribute, columns))).ToArray();
        if (missing.Length > 0)
        {
            return $"does not have every attribute the source layer lists (missing: {string.Join(", ", missing)}), so it is not that layer's table";
        }

        // GeoServer leaves the primary key out of the attributes unless the datastore exposes it.
        var hidesPrimaryKeys = !string.Equals(
            TryGetStringParameter(source.Store.ConnectionParameters, "Expose primary keys"), "true", StringComparison.OrdinalIgnoreCase);
        var unlisted = columns
            .Where(column => !column.IsBookkeeping && !(column.IsKey && hidesPrimaryKeys) && !attributeNames.Any(attribute => IsColumnOf(column, attribute, columns)))
            .Select(static column => column.Name)
            .ToArray();
        return unlisted.Length > 0
            ? $"has columns the source layer does not list: {string.Join(", ", unlisted)}"
            : null;
    }

    // Loading a table may fold the case of its column names. An exact match wins over a folded one.
    private static bool IsColumnOf(MigrationTableColumn column, string attribute, MigrationTableColumn[] columns)
        => column.Name == attribute
            || column.SourceName == attribute
            || (string.Equals(column.Name, attribute, StringComparison.OrdinalIgnoreCase)
                && columns.Count(other => string.Equals(other.Name, attribute, StringComparison.OrdinalIgnoreCase)) == 1);
}
