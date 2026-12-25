// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.FileImport;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class OgcWfsImportService
{
    // Rebuilds what the layers published from a table serve; false when one still serves its previous rows.
    internal Func<ImportedSnapshotRefresher.ImportedTable, Task<bool>>? RefreshPublishedLayers { get; set; }

    private async Task<bool> RefreshReplacedLayersAsync(OgcWfsImportRequest request, OgcWfsImportedFeatureType imported)
        => !request.OverwriteExisting
           || RefreshPublishedLayers is null
           || imported.Classification != MigrationFidelityAutomationStatuses.Automated
           || await RefreshPublishedLayers(new(imported.TargetSchema, imported.TargetTable!)).ConfigureAwait(false);

    internal static void LogPublishedLayersNotRefreshed(ILogger<OgcWfsImportService> logger, string tableName, Exception exception)
        => Log.PublishedLayersNotRefreshed(logger, tableName, exception);

    private static async Task RequirePublishedLayersKeepTheirContractAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        var live = new PublishedImportLayers.Table(promotion.MetadataSchema, promotion.Schema, promotion.TargetTable);
        var layers = await PublishedImportLayers.ReadAsync(transaction, live, cancellationToken).ConfigureAwait(false);
        if (layers.Count == 0)
        {
            return;
        }

        var differences = new List<string>();
        var liveGeometry = await ReadGeometryTypeAsync(transaction, promotion.Schema, promotion.TargetTable).ConfigureAwait(false);
        var newGeometry = await ReadGeometryTypeAsync(transaction, promotion.Schema, promotion.StagingTable).ConfigureAwait(false);
        if (liveGeometry is not null && liveGeometry != newGeometry && (newGeometry is null || liveGeometry != "GEOMETRY"))
        {
            differences.Add($"the geometry changes from {liveGeometry} to {newGeometry ?? "none"}");
        }

        if (newGeometry is not null)
        {
            differences.AddRange(layers.Where(layer => layer.Srid != promotion.Srid).Select(layer => string.Create(
                CultureInfo.InvariantCulture,
                $"layer '{layer.Name}': coordinate system changes from EPSG:{layer.Srid} to EPSG:{promotion.Srid}")));
        }

        differences.AddRange(await ReplaceImportPublishedFieldGuard.DescribeBrokenFieldsAsync(
            transaction, new ImportPublishedGeometryGuard.StagedGeometry(live, promotion.StagingTable), cancellationToken).ConfigureAwait(false));
        if (differences.Count > 0)
        {
            throw new WfsPublishedContractException(differences);
        }

        if (newGeometry is not null)
        {
            await RequireServableRowsAsync(transaction, promotion, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RequireServableRowsAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        try
        {
            await PostgreSqlLayerPublishingService.RequireServableByLayersOfAsync(
                new(transaction, promotion.Schema, promotion.StagingTable) { GeometryColumn = "geom" },
                new(promotion.MetadataSchema, promotion.Schema, promotion.TargetTable),
                cancellationToken).ConfigureAwait(false);
        }
        catch (LayerPublishingException ex)
        {
            throw new WfsPublishedContractException([ex.Message]);
        }
    }

    private static async Task<string?> ReadGeometryTypeAsync(NpgsqlTransaction transaction, string schema, string table)
    {
        await using var command = new NpgsqlCommand("""
            SELECT replace(upper(type), 'MULTI', '') FROM geometry_columns
            WHERE f_table_schema = @schema AND f_table_name = @table AND f_geometry_column = 'geom'
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) as string;
    }
}
