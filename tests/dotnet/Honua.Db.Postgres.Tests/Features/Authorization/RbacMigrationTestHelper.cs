// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Authorization;

internal static class RbacMigrationTestHelper
{
    public const string IdentityFingerprintSql = """
        SELECT (SELECT string_agg(role_id::text || ':' || name, ',' ORDER BY role_id) FROM "{schema}".rbac_roles)
            || '/' || (SELECT string_agg(role_id::text || ':' || user_id, ',' ORDER BY role_id, user_id)
                      FROM "{schema}".rbac_role_memberships)
        """;

    public static async Task ApplyMigrationAsync(PostgresFixture fixture, string schema, string pattern)
    {
        var directory = RepositoryPaths.Resolve("src", "Honua.Server", "Migrations");
        var path = Directory.EnumerateFiles(directory, pattern).Single();
        await ExecuteAsync(fixture, schema, (await File.ReadAllTextAsync(path))
            .Replace("$HonuaSchema$", "\"{schema}\"", StringComparison.Ordinal));
    }

    public static async Task ExecuteAsync(PostgresFixture fixture, string schema, string sql)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql.Replace("{schema}", schema, StringComparison.Ordinal), connection);
        await command.ExecuteNonQueryAsync();
    }

    public static async Task<string> ScalarAsync(PostgresFixture fixture, string schema, string sql)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql.Replace("{schema}", schema, StringComparison.Ordinal), connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
