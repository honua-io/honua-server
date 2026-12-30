// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

// Pooled sessions carry the serving statement timeout (Limits:Connections:StatementTimeout, 30 s by default).
// Background work replaces it for one transaction only, so the pooled session keeps its serving limits afterwards.
internal static class TransactionStatementBudget
{
    internal static async Task ApplyAsync(NpgsqlTransaction transaction, TimeSpan budget, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('statement_timeout', @limit, true)", transaction.Connection, transaction);
        command.Parameters.AddWithValue("limit", ToSetting(budget));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Keeps a stricter limit that the session or transaction already has; zero means the session has none.
    internal static async Task TightenAsync(NpgsqlTransaction transaction, TimeSpan budget, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT set_config('statement_timeout', LEAST(NULLIF(setting::bigint, 0), @limit_ms)::text, true)
            FROM pg_catalog.pg_settings WHERE name = 'statement_timeout'
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("limit_ms", (long)Math.Ceiling(budget.TotalMilliseconds));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // The client-side command timeout must not cancel a read the server still allows.
    internal static int CommandTimeoutSeconds(TimeSpan budget) => (int)Math.Ceiling(budget.TotalSeconds);

    internal static string ToSetting(TimeSpan budget)
        => ((long)Math.Ceiling(budget.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture) + "ms";
}
