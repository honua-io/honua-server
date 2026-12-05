// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

// A relation that is a member of an installed extension belongs to that extension, whatever its name or schema:
// PostgreSQL records the membership in pg_depend, and dropping the extension drops the relation with it.
internal static class ExtensionOwnedTables
{
    private const string MembersSql = """
        SELECT namespace.nspname, relation.relname
        FROM pg_catalog.pg_depend AS dependency
        JOIN pg_catalog.pg_class AS relation
          ON dependency.classid = 'pg_catalog.pg_class'::regclass AND dependency.objid = relation.oid
        JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = relation.relnamespace
        WHERE dependency.refclassid = 'pg_catalog.pg_extension'::regclass
          AND dependency.deptype = 'e'
          AND relation.relkind IN ('r', 'p', 'v', 'm', 'f');
        """;

    public static async Task<HashSet<DatabaseTableName>> ReadAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var members = new HashSet<DatabaseTableName>();
        await using var command = new NpgsqlCommand(MembersSql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            members.Add(new DatabaseTableName(reader.GetString(0), reader.GetString(1)));
        }

        return members;
    }
}
