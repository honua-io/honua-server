// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    // The published contract is checked, and a keyed replacement takes the object ids of the keys it keeps, before the swap.
    private async Task<(IReadOnlyList<GeometryFamilyViews.Detached> FamilyViews, ImportAddedColumns.TableBeforeImport? ReplacedTable)> ReplaceLiveTableAsync(
        NpgsqlTransaction transaction, (StagingPromotion Promotion, string? PreviousType) replacement, CancellationToken cancellationToken)
    {
        var promotion = replacement.Promotion;
        var contract = ReplacementContract(promotion, replacement.PreviousType);
        await ReplaceImportFieldDrift.FollowPublishedTypesAsync(transaction, contract, cancellationToken);
        await ImportPublishedGeometryGuard.ThrowIfContractChangesAsync(transaction, contract, cancellationToken);
        if (promotion.KeyField is { } key && promotion.ExpectedIdentity is not null)
        {
            await ImportKeyFields.KeepObjectIdsAsync(
                new(transaction, promotion.Schema, (promotion.Table, promotion.StagingTable)), key, cancellationToken);
        }

        await RecordStagedGeometryTypeAsync(transaction, replacement, cancellationToken);
        await RequireServableRowsAsync(transaction, promotion, cancellationToken);
        var stagedKeyIndex = await IndexStagedKeyAsync(transaction, promotion, cancellationToken);
        var replacedTable = promotion.ExpectedIdentity is null ? null
            : await ImportAddedColumns.ReadBeforeReplaceAsync(transaction.Connection!, contract.Live, cancellationToken);
        var familyViews = await SwapIntoTargetAsync(transaction, promotion, cancellationToken);
        if (stagedKeyIndex is not null)
        {
            await ImportKeyFields.RenameKeyIndexAsync(
                transaction, (promotion.Schema, stagedKeyIndex, promotion.Table), cancellationToken);
        }

        return (familyViews, replacedTable);
    }

    // Runs before the rows are checked for publication, which reads the column's type.
    private static async Task RecordStagedGeometryTypeAsync(
        NpgsqlTransaction transaction, (StagingPromotion Promotion, string? PreviousType) replacement, CancellationToken cancellationToken)
    {
        var (promotion, previousType) = replacement;
        if (promotion.ExpectedIdentity is null || previousType is not null)
        {
            await RefreshImportedGeometryTypeAsync(
                transaction.Connection!, promotion.Schema, promotion.StagingTable, cancellationToken, transaction, previousType);
        }
    }

    // Returns the name of the index, or null when the dataset has no key field.
    private static async Task<string?> IndexStagedKeyAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
        => promotion.KeyField is { } key
            ? await EnsureUpsertKeyAsync(
                transaction.Connection!, promotion.Schema, promotion.StagingTable, [.. key.Names], cancellationToken, transaction)
            : null;

    // Throws LayerPublishingException when this caller could not refresh a layer published from the table.
    internal Func<ImportCommitScope, CancellationToken, Task>? RequirePublishedLayersAccessible { get; init; }

    private async Task RequireServableRowsAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        if (promotion.ExpectedIdentity is null)
        {
            return;
        }

        var scope = new ImportCommitScope
        {
            Transaction = transaction,
            Schema = promotion.Schema,
            PhysicalTable = promotion.Table,
            StagingTable = promotion.StagingTable,
            FeatureCount = promotion.FeatureCount,
            ReplacesExistingTable = true
        };
        if (promotion.ReplacementAdmission is { } admit)
        {
            await admit(scope, cancellationToken);
            return;
        }

        if (RequirePublishedLayersAccessible is not null)
        {
            await RequirePublishedLayersAccessible(scope, cancellationToken);
        }

        await PostgreSqlLayerPublishingService.RequireServableByLayersOfAsync(
            new(transaction, promotion.Schema, promotion.StagingTable) { GeometryColumn = "geometry" },
            new(_schemaConfiguration.MetadataSchema, promotion.Schema, promotion.Table),
            cancellationToken);
    }

    private static string? TargetRefusalCode(Exception exception) => exception switch
    {
        ImportTargetExistsException => ImportValidationErrorCodes.TargetExists,
        ImportTargetPublishedElsewhereException => ImportValidationErrorCodes.TargetPublishedElsewhere,
        LayerPublishingException => ImportValidationErrorCodes.PublicationRefused,
        _ => null
    };

    private async Task RecordKeyFieldAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        if (promotion.KeyField is not { } key)
        {
            return;
        }

        await ImportKeyFields.WriteAsync(
            new(transaction, new(_schemaConfiguration.MetadataSchema, promotion.Schema, promotion.Table)), key, cancellationToken);
        await EnsureUpsertKeyAsync(transaction.Connection!, promotion.Schema, promotion.Table, [.. key.Names], cancellationToken, transaction);
    }
}
