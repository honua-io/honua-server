// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesImportService
{
    private PublishedImportLayers.IntendedPublication IntendedPublicationOf(GeoservicesImportRequest request, string targetSchema)
        => new(
            new(_schemaConfiguration.MetadataSchema, targetSchema, request.TableName),
            request.AutoPublish && !string.IsNullOrWhiteSpace(request.ServiceName) ? request.ServiceName.Trim() : null);

    // A publish of this table finishes first, or waits until the swap commits. Always acquired BEFORE any table lock.
    private static async Task AdmitReplacementAsync(
        NpgsqlTransaction transaction, PublishedImportLayers.IntendedPublication publication, CancellationToken cancellationToken)
    {
        await ImportedDatasetSpatialMetadata.LockTargetAsync(
            transaction, (publication.Table.Schema, publication.Table.Name), cancellationToken);
        await PublishedImportLayers.ThrowIfPublishedByAnotherServiceAsync(transaction, publication, cancellationToken);
    }

    private sealed class ReplacementSwapState
    {
        public NpgsqlTransaction? ActiveTransaction { get; set; }

        public NpgsqlTransaction? SwapTransaction { get; set; }

        public string? StagingTable { get; set; }
    }

    // Runs inside the short swap transaction after staging is committed and full-table checks already passed on staging.
    // Acquires the publish advisory lock FIRST to prevent AB-BA deadlocks with concurrent publishes/imports.
    // Re-verifies tenant accessibility and the published contract against the live target under the lock (when !AutoPublish,
    // DescribeProblemsAsync also re-checks staging in case a layer was published while the transfer ran).
    // Returns the layers that read the table.
    private async Task<IReadOnlyList<int>> ReplaceTargetAsync(
        NpgsqlTransaction transaction,
        (PublishedImportLayers.IntendedPublication Publication, GeoservicesLayerPublicationService.StagedLayer Rows) replacement,
        CancellationToken cancellationToken)
    {
        var target = replacement.Publication.Table;
        var connection = transaction.Connection!;
        await AdmitReplacementAsync(transaction, replacement.Publication, cancellationToken);
        await ImportTableOwnership.AssertOwnedAsync(connection, target.Schema, target.Name, cancellationToken);
        await ImportTableOwnership.AssertExistingOwnedAsync(connection, target.Schema, replacement.Rows.StagingTable, cancellationToken);
        if (!replacement.Rows.Layer.Request.AutoPublish)
        {
            await _layerPublicationService.RequirePublishedLayersAccessibleAsync(transaction, replacement.Rows, cancellationToken);
        }

        await RequireCatalogContractHoldsAsync(transaction, replacement.Rows, cancellationToken);
        var replacedTable = await ImportAddedColumns.ReadBeforeReplaceAsync(connection, target, cancellationToken);
        await SwapStagingIntoTargetAsync(
            connection, target.Schema, replacement.Rows.StagingTable, target.Name, cancellationToken);
        await ImportAddedColumns.MarkIfPublishedAsync(transaction, replacedTable, cancellationToken);
        var layers = await PublishedImportLayers.ReadAsync(transaction, target, cancellationToken);
        return [.. layers.Select(static layer => layer.Id)];
    }

    private static async Task RequireCatalogContractHoldsAsync(
        NpgsqlTransaction transaction, GeoservicesLayerPublicationService.StagedLayer staged, CancellationToken cancellationToken)
    {
        var (request, _, source) = staged.Layer;
        var contract = new ImportReplacementContract.Replacement(
            staged.Target, staged.StagingTable, ResolveTargetSrid(request.TargetSrid, source));
        var problems = request.AutoPublish
            ? await ImportReplacementContract.DescribeProblemsOfRepublishedLayersAsync(transaction, contract, cancellationToken)
            : await ImportReplacementContract.DescribeProblemsAsync(transaction, contract, cancellationToken);
        if (problems.Count > 0)
        {
            throw new GeoservicesImportAbortedException(
                $"The layers published from table '{request.TableName}' cannot serve the new rows, so the existing table was kept: "
                + string.Join("; ", problems))
            {
                ErrorCode = ImportValidationErrorCodes.PublicationRefused
            };
        }
    }

    private static async Task AdmitPreDownloadAsync(
        NpgsqlTransaction transaction, PublishedImportLayers.IntendedPublication publication, CancellationToken cancellationToken)
    {
        await PublishedImportLayers.ThrowIfPublishedByAnotherServiceAsync(transaction, publication, cancellationToken);
        await ImportTableOwnership.AssertExistingOwnedWithoutLockAsync(
            transaction.Connection!, (publication.Table.Schema, publication.Table.Name), cancellationToken);
    }

    private async Task ReleaseSwapResourcesAsync(
        ReplacementSwapState swapState, (NpgsqlConnection Connection, string Schema) target)
    {
        if (swapState.SwapTransaction is not null)
        {
            await swapState.SwapTransaction.DisposeAsync();
        }

        if (swapState.StagingTable is not null)
        {
            await DropAbandonedStagingTableAsync(target.Connection, target.Schema, swapState.StagingTable);
        }
    }

    private async Task<IReadOnlyList<int>> CommitStagingAndSwapAsync(
        (ReplacementSwapState State, NpgsqlTransaction StagingTransaction) context,
        (PublishedImportLayers.IntendedPublication Publication, GeoservicesLayerPublicationService.StagedLayer Rows) replacement,
        CancellationToken cancellationToken)
    {
        var (state, stagingTransaction) = context;
        await _layerPublicationService.RequireReplacedRowsCanBeServedAsync(stagingTransaction, replacement.Rows, cancellationToken);
        await stagingTransaction.CommitSafelyAsync(cancellationToken);
        // Once staging commits, never try to roll back stagingTransaction again; track the table for cleanup immediately.
        state.ActiveTransaction = null;
        state.StagingTable = replacement.Rows.StagingTable;
        try
        {
            state.SwapTransaction = await stagingTransaction.Connection!.BeginTransactionAsync(cancellationToken);
            state.ActiveTransaction = state.SwapTransaction;
            await ImportStatementBudget.ApplyToStatementsAsync(state.SwapTransaction, cancellationToken);
            return await ReplaceTargetAsync(state.SwapTransaction, replacement, cancellationToken);
        }
        catch
        {
            await RollbackAfterFailureAsync(state.SwapTransaction, ImportFailureStage.Finalizing, replacement.Publication.Table.Name);
            state.ActiveTransaction = null;
            throw;
        }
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
