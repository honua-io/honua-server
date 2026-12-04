// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal static class SessionAdvisoryLock
{
    // A failed statement can leave the connection closed or broken. Its session, and every advisory
    // lock it held, has then ended, and unlocking would replace the original error with
    // "Connection is not open".
    public static async Task ReleaseAsync(NpgsqlConnection connection, string key)
    {
        if (connection.State != ConnectionState.Open)
        {
            return;
        }

        await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@lock_key, 0))", connection);
        command.Parameters.AddWithValue("lock_key", key);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
