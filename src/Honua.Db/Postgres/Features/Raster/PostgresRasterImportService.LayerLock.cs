// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Diagnostics;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterImportService
{
    // Stable namespace for PostgreSQL two-key advisory locks used by raster imports.
    internal const int RasterImportLayerLockNamespace = 0x0484_5221;

    private static readonly TimeSpan _layerLockWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _layerLockPollInterval = TimeSpan.FromMilliseconds(250);

    // The holder keeps the lock for its whole import, so waiting is bounded and the caller is told to retry.
    private static async Task AcquireLayerImportLockAsync(
        DbTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (!await TryAcquireLayerImportLockAsync(transaction, layerId, cancellationToken).ConfigureAwait(false))
        {
            if (waited.Elapsed >= _layerLockWait)
            {
                throw new RasterImportRequestException(new RasterImportRefusal(
                    $"Another raster import into layer {layerId} is still running. Retry after it completes.",
                    RasterImportFailureKind.LayerBusy));
            }

            await Task.Delay(_layerLockPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> TryAcquireLayerImportLockAsync(
        DbTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_try_advisory_xact_lock(@namespace, @layerId);";
        command.AddParameter("@namespace", RasterImportLayerLockNamespace);
        command.AddParameter("@layerId", layerId);

        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }
}
