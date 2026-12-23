// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal readonly record struct PostgresCommandContext(
    NpgsqlConnection Connection, NpgsqlTransaction? Transaction, CancellationToken CancellationToken)
{
    public NpgsqlCommand Command(string sql) => new(sql, Connection, Transaction);
}
