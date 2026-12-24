// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// Whole-table import passes and the wait for another import of the same table run under the import's own budget
// instead of the serving statement timeout.
internal static class ImportStatementBudget
{
    internal static readonly TimeSpan Limit = TimeSpan.FromHours(1);

    internal static readonly int CommandTimeoutSeconds = TransactionStatementBudget.CommandTimeoutSeconds(Limit);

    private static readonly string LimitSetting = TransactionStatementBudget.ToSetting(Limit);

    // Lock waits keep the session's lock timeout, so a long-running reader cannot stall the swap indefinitely.
    internal static Task ApplyToStatementsAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => TransactionStatementBudget.ApplyAsync(transaction, Limit, cancellationToken);

    // The transaction stays open while the import waits for its source, so it may idle for as long as a statement may run.
    internal static Task ApplyToRemoteTransferAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => ApplyToSettingsAsync(transaction, "idle_in_transaction_session_timeout", cancellationToken);

    // A second import of the same table queues behind the first instead of failing after the serving lock timeout.
    internal static Task ApplyToStatementsAndLockWaitsAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => ApplyToSettingsAsync(transaction, "lock_timeout", cancellationToken);

    private static async Task ApplyToSettingsAsync(
        NpgsqlTransaction transaction, string additionalSetting, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('statement_timeout', @limit, true), set_config(@setting, @limit, true)",
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("limit", LimitSetting);
        command.Parameters.AddWithValue("setting", additionalSetting);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
