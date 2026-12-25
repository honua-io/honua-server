// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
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

    // Throws LayerPublishingException when this caller could not refresh a layer published from the table.
    internal Func<ImportCommitScope, CancellationToken, Task>? RequirePublishedLayersAccessible { get; set; }

    private async Task RequirePublishedLayersKeepTheirContractAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        await RequireRefreshableLayersAsync(transaction, promotion, cancellationToken).ConfigureAwait(false);
        var live = new PublishedImportLayers.Table(promotion.MetadataSchema, promotion.Schema, promotion.TargetTable);
        var problems = await ImportReplacementContract.DescribeProblemsAsync(
            transaction, new(live, promotion.StagingTable, promotion.Srid), cancellationToken).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            throw new WfsPublishedContractException(problems);
        }
    }

    private async Task RequireRefreshableLayersAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        if (RequirePublishedLayersAccessible is null)
        {
            return;
        }

        var scope = new ImportCommitScope
        {
            Transaction = transaction,
            Schema = promotion.Schema,
            PhysicalTable = promotion.TargetTable,
            StagingTable = promotion.StagingTable,
            FeatureCount = 0,
            ReplacesExistingTable = true
        };
        try
        {
            await RequirePublishedLayersAccessible(scope, cancellationToken).ConfigureAwait(false);
        }
        catch (LayerPublishingException ex)
        {
            throw new WfsPublishedContractException([ex.Message]);
        }
    }
}
