// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterImportService
{
    // Constant because only one best-effort phase is in flight at a time, so the
    // SAVEPOINT/RELEASE/ROLLBACK TO names always match.
    private const string BestEffortSavepointName = "honua_raster_best_effort";

    private sealed record BestEffortScope
    {
        public required DbTransaction Transaction { get; init; }
        public required int LayerId { get; init; }
        public required long RasterId { get; init; }
        public required List<string> Warnings { get; init; }
    }

    private sealed record BestEffortPhase
    {
        public required string Name { get; init; }
        public required Func<DbCommand, Task> Work { get; init; }
        public required Func<PostgresException, string> DescribeFailure { get; init; }
    }

    private async Task RunBestEffortPhaseAsync(
        BestEffortScope scope,
        BestEffortPhase phase,
        CancellationToken cancellationToken)
    {
        await ExecuteSavepointCommandAsync(scope.Transaction, $"SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var command = scope.Transaction.Connection!.CreateCommand())
            {
                command.Transaction = scope.Transaction;
                await phase.Work(command).ConfigureAwait(false);
            }

            await ExecuteSavepointCommandAsync(
                scope.Transaction, $"RELEASE SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex)
        {
            PostgresRasterImportLog.BestEffortPhaseFailed(_logger, ex, phase.Name, scope.LayerId, scope.RasterId);

            // Roll the failed statement back to the savepoint so the import transaction is
            // usable again (clearing the 25P02 abort state), then downgrade to a warning.
            await ExecuteSavepointCommandAsync(
                scope.Transaction, $"ROLLBACK TO SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
            await ExecuteSavepointCommandAsync(
                scope.Transaction, $"RELEASE SAVEPOINT {BestEffortSavepointName}", cancellationToken).ConfigureAwait(false);
            scope.Warnings.Add(phase.DescribeFailure(ex));
        }
    }

    private static async Task ExecuteSavepointCommandAsync(
        DbTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
