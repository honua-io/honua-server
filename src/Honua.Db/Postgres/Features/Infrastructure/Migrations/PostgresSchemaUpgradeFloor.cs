// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

internal sealed record PostgresSchemaUpgradeFloor(string Release, string Migration)
{
    private const string DeclarationResource = "Honua.Db.Postgres.released-schemas.v1.json";

    // The journal also holds provider scripts, which a host can record before any application migration has run.
    private string ApplicationMigrationPrefix => Migration[..(Migration.IndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)];

    internal static PostgresSchemaUpgradeFloor ReadDeclared()
    {
        using var declaration = typeof(PostgresSchemaUpgradeFloor).Assembly.GetManifestResourceStream(DeclarationResource)
            ?? throw new InvalidOperationException($"The {DeclarationResource} resource is not embedded.");
        using var document = JsonDocument.Parse(declaration);
        var floor = document.RootElement.GetProperty("upgradeFloor");
        return new PostgresSchemaUpgradeFloor(
            floor.GetProperty("release").GetString()!,
            floor.GetProperty("migration").GetString()!);
    }

    internal async Task VerifyAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (await IsBelowFloorAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            throw new DatabaseUpgradeNotSupportedException(Release);
        }
    }

    private async Task<bool> IsBelowFloorAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var journalExists = new NpgsqlCommand(
            "SELECT to_regclass('public.schema_versions') IS NOT NULL", connection);
        if (await journalExists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
        {
            return false;
        }

        await using var belowFloor = new NpgsqlCommand(
            """
            SELECT COALESCE(bool_or(starts_with(scriptname, @applicationPrefix)), false)
                AND NOT COALESCE(bool_or(scriptname = @floor), false)
            FROM public.schema_versions
            """,
            connection);
        belowFloor.Parameters.AddWithValue("applicationPrefix", ApplicationMigrationPrefix);
        belowFloor.Parameters.AddWithValue("floor", Migration);
        return await belowFloor.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }
}
