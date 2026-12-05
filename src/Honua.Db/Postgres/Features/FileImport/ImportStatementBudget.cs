// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// Pooled sessions carry the serving statement timeout (Limits:Connections:StatementTimeout, 30 s by default).
// Whole-table import passes and the wait for another import of the same table run under the import's own budget
// instead, set for one transaction only so the pooled session keeps its serving limits afterwards.
internal static class ImportStatementBudget
{
    internal static readonly TimeSpan Limit = TimeSpan.FromHours(1);

    private static readonly string LimitSetting =
        ((long)Limit.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + "ms";

    // Lock waits keep the session's lock timeout, so a long-running reader cannot stall the swap indefinitely.
    internal static Task ApplyToStatementsAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => ApplyAsync(transaction, "SELECT set_config('statement_timeout', @limit, true)", cancellationToken);

    // A second import of the same table queues behind the first instead of failing after the serving lock timeout.
    internal static Task ApplyToStatementsAndLockWaitsAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => ApplyAsync(
            transaction,
            "SELECT set_config('statement_timeout', @limit, true), set_config('lock_timeout', @limit, true)",
            cancellationToken);

    private static async Task ApplyAsync(NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("limit", LimitSetting);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
