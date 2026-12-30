// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.FileImport;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesImportService
{
    private PublishedImportLayers.IntendedPublication IntendedPublicationOf(GeoservicesImportRequest request, string targetSchema)
        => new(
            new(_schemaConfiguration.MetadataSchema, targetSchema, request.TableName),
            request.AutoPublish && !string.IsNullOrWhiteSpace(request.ServiceName) ? request.ServiceName.Trim() : null);

    // A publish of this table finishes first, or waits until the import has committed.
    private static async Task AdmitReplacementAsync(
        NpgsqlTransaction transaction, PublishedImportLayers.IntendedPublication publication, CancellationToken cancellationToken)
    {
        await ImportedDatasetSpatialMetadata.LockTargetAsync(
            transaction, (publication.Table.Schema, publication.Table.Name), cancellationToken);
        await PublishedImportLayers.ThrowIfPublishedByAnotherServiceAsync(transaction, publication, cancellationToken);
    }

    // Everything that can refuse the new rows reads the staging table, so readers keep the earlier rows until the swap.
    // Returns the layers that read the table.
    private async Task<IReadOnlyList<int>> ReplaceTargetAsync(
        NpgsqlTransaction transaction,
        (PublishedImportLayers.IntendedPublication Publication, GeoservicesLayerPublicationService.StagedLayer Rows) replacement,
        CancellationToken cancellationToken)
    {
        var target = replacement.Publication.Table;
        // A layer can have moved to another service since the transfer began.
        await PublishedImportLayers.ThrowIfPublishedByAnotherServiceAsync(transaction, replacement.Publication, cancellationToken);
        await _layerPublicationService.RequireReplacedRowsCanBeServedAsync(transaction, replacement.Rows, cancellationToken);
        var replacedTable = await ImportAddedColumns.ReadBeforeReplaceAsync(transaction.Connection!, target, cancellationToken);
        await SwapStagingIntoTargetAsync(
            transaction.Connection!, target.Schema, replacement.Rows.StagingTable, target.Name, cancellationToken);
        await ImportAddedColumns.MarkIfPublishedAsync(transaction, replacedTable, cancellationToken);
        var layers = await PublishedImportLayers.ReadAsync(transaction, target, cancellationToken);
        return [.. layers.Select(static layer => layer.Id)];
    }

    private static string? AbortCodeOf(Exception exception) => (exception as GeoservicesImportAbortedException)?.ErrorCode;

    private static void RequireCompleteRead(MigrationFidelitySourceSnapshotInput source, int received, string tableName)
    {
        if (DescribeIncompleteRead(source, received) is { } incompleteRead)
        {
            throw new GeoservicesImportAbortedException($"{incompleteRead}, so the existing table '{tableName}' was kept.");
        }
    }

    // A source that shrank while it was read is complete at its lower count.
    private static string? DescribeIncompleteRead(MigrationFidelitySourceSnapshotInput source, int received)
    {
        var counts = new[] { source.CountBeforeTransfer, source.CountAfterTransfer }.OfType<long>().ToArray();
        if (counts.Length == 0)
        {
            return received == 0 ? "The source returned no features and did not report how many it holds" : null;
        }

        return counts.Min() > received
            ? string.Create(CultureInfo.InvariantCulture, $"The source returned {received} of the {counts.Min()} feature(s) it reports")
            : null;
    }
}
