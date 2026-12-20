// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class AuditLogChainNumberingMigrationTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private const string Migration = "274_NumberAuditLogChain.sql";

    [IntegrationTest]
    public async Task NumberingMigration_Replayed_KeepsExistingRows_AndRefusesTruncate()
    {
        var schema = await database.CreateIsolatedSchemaAsync(nameof(AuditLogChainNumberingMigrationTests));
        try
        {
            foreach (var script in new[] { "033_CreateAuditLog.sql", "069_AddAuditLogHashChain.sql", "168_AddAgentAuditActor.sql", Migration, Migration })
            {
                await ApplyAsync(script, schema);
            }

            await InsertAsync(schema, null);
            await InsertAsync(schema, 1);
            var emptying = () => database.ExecuteAsync($"TRUNCATE \"{schema}\".audit_log");
            await emptying.Should().ThrowAsync<PostgresException>();

            (await CountAsync(schema)).Should().Be(2);
        }
        finally
        {
            await database.DropSchemaAsync(schema);
        }
    }

    [UnitTest]
    public async Task NumberingMigration_IsAnExpandMigration()
    {
        var sql = await ReadMigrationAsync(Migration);

        MigrationSafetyClassifier.Classify(Migration, sql).Classification
            .Should().Be(MigrationSafetyClassification.Expand);
        MigrationReaderCompatibility.Declare(Migration, sql).Classification
            .Should().Be(MigrationReaderCompatibilityClassification.Expand);
    }

    private Task InsertAsync(string schema, long? sequence)
        => database.ExecuteAsync($"""
            INSERT INTO "{schema}".audit_log
                (timestamp, event_type, actor, actor_type, resource_type, action, outcome, correlation_id, chain_seq)
            VALUES (now(), 'AdminAction', 'principal', 'System', 'test', 'test', 'Success', 'migration-test', {sequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"})
            """);

    private async Task<long> CountAsync(string schema)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM \"{schema}\".audit_log", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ApplyAsync(string suffix, string schema)
    {
        var sql = (await ReadMigrationAsync(suffix))
            .Replace("$HonuaSchema$.", $"\"{schema}\".", StringComparison.Ordinal)
            .Replace("honua.", $"\"{schema}\".", StringComparison.Ordinal);
        await database.ExecuteDdlUnderLockAsync(sql, schema);
    }

    private static async Task<string> ReadMigrationAsync(string suffix)
    {
        var assembly = typeof(Program).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(name => name.EndsWith(suffix, StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
