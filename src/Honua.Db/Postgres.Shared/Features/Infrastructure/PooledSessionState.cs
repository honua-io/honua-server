// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

// Whether what a database session holds is still there when the pool next hands that session out.
// That is so for the long-lived pooled sessions that also keep their prepared statements. It is not
// for multiplexed, unpooled or reset-on-return sessions, nor in the role-defaults mode, which leaves
// sessions free of state so that a connection proxy can share them.
internal static class PooledSessionState
{
    // Keyed by the data source's own string instance, so no copy of a credential outlives its pool.
    private static readonly ConditionalWeakTable<string, StrongBox<bool>> Survives = new();

    public static bool SurvivesLease(NpgsqlConnection connection) =>
        Survives.GetValue(connection.ConnectionString, static connectionString => new StrongBox<bool>(
            new NpgsqlConnectionStringBuilder(connectionString)
                is { Pooling: true, NoResetOnClose: true, Multiplexing: false, MaxAutoPrepare: > 0 })).Value;
}
