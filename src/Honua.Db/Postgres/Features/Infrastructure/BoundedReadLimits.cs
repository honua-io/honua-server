// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal static class BoundedReadLimits
{
    internal const int DefaultListCommandTimeoutSeconds = 30;
    internal const int DefaultMaxRows = 10_000;
    internal const int DefaultMaxFormVersions = 1_000;

    internal static void Configure(
        NpgsqlCommand command,
        int maxRows,
        string parameterName = "max_rows_plus_one")
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        ArgumentOutOfRangeException.ThrowIfEqual(maxRows, int.MaxValue);

        command.CommandTimeout = DefaultListCommandTimeoutSeconds;
        command.Parameters.AddWithValue(parameterName, NpgsqlDbType.Integer, maxRows + 1);
    }

    internal static void ConfigurePositional(NpgsqlCommand command, int maxRows)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        ArgumentOutOfRangeException.ThrowIfEqual(maxRows, int.MaxValue);

        command.CommandTimeout = DefaultListCommandTimeoutSeconds;
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, maxRows + 1);
    }

    internal static void EnsureWithinLimit(int rowCount, int maxRows, string subject)
    {
        if (rowCount > maxRows)
        {
            throw new InvalidOperationException(
                $"{subject} exceeds the configured read cap of {maxRows} rows.");
        }
    }
}
