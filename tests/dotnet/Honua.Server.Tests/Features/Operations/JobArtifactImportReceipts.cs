// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.OperationsToolset;

// The shared test database skips migrations; apply the shipped receipt migrations the
// durable job-artifact import ledger needs (idempotent).
internal static class JobArtifactImportReceipts
{
    private static readonly string[] Migrations =
        ["138_CreateJobArtifactImportReceipt.sql", "225_AddDiscardedAtToJobArtifactImportReceipt.sql"];

    public static async Task InstallAsync(WebAppFixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        var metadataSchema = fixture.Services.GetRequiredService<IConfiguration>()["Database:Schema"] ?? "honua";
        foreach (var file in Migrations)
        {
            var script = await File.ReadAllTextAsync(RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", file));
            await using var command = new NpgsqlCommand(
                script.Replace("$HonuaSchema$", $"\"{metadataSchema}\"", StringComparison.Ordinal), connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
