// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    // The published contract is checked, and a keyed replacement takes the object ids of the keys it keeps, before the swap.
    private async Task<IReadOnlyList<GeometryFamilyViews.Detached>> ReplaceLiveTableAsync(
        NpgsqlTransaction transaction, (StagingPromotion Promotion, string? PreviousType) replacement, CancellationToken cancellationToken)
    {
        var promotion = replacement.Promotion;
        await ImportPublishedGeometryGuard.ThrowIfContractChangesAsync(
            transaction, ReplacementContract(promotion, replacement.PreviousType), cancellationToken);
        if (promotion.KeyField is { } key && promotion.ExpectedIdentity is not null)
        {
            await ImportKeyFields.KeepObjectIdsAsync(
                new(transaction, promotion.Schema, (promotion.Table, promotion.StagingTable)), key, cancellationToken);
        }

        return await SwapIntoTargetAsync(transaction, promotion, cancellationToken);
    }

    private async Task RecordKeyFieldAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        if (promotion.KeyField is not { } key)
        {
            return;
        }

        await ImportKeyFields.WriteAsync(
            new(transaction, new(_schemaConfiguration.MetadataSchema, promotion.Schema, promotion.Table)), key, cancellationToken);
        await EnsureUpsertKeyAsync(transaction.Connection!, promotion.Schema, promotion.Table, [key.Name], cancellationToken, transaction);
    }
}
