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
    public async Task NumberingMigration_OnPopulatedLog_KeepsRowsUnnumbered_AndRefusesTruncate()
    {
        var schema = await database.CreateIsolatedSchemaAsync(nameof(AuditLogChainNumberingMigrationTests));
        try
        {
            foreach (var script in new[] { "033_CreateAuditLog.sql", "069_AddAuditLogHashChain.sql", "168_AddAgentAuditActor.sql" })
            {
                await ApplyAsync(script, schema);
            }

            await InsertBeforeNumberingAsync(schema, "before-1");
            await InsertBeforeNumberingAsync(schema, "before-2");
            var before = await ReadRowsAsync(schema);

            await ApplyAsync(Migration, schema);
            await ApplyAsync(Migration, schema);

            (await ReadRowsAsync(schema)).Should().Equal(before);
            (await CountNumberedAsync(schema)).Should().Be(0);
            await InsertAsync(schema, 1);
            (await CountNumberedAsync(schema)).Should().Be(1);
            var emptying = () => database.ExecuteAsync($"TRUNCATE \"{schema}\".audit_log");
            await emptying.Should().ThrowAsync<PostgresException>();
            (await ReadRowsAsync(schema)).Should().HaveCount(3);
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

    private Task InsertBeforeNumberingAsync(string schema, string correlationId)
        => database.ExecuteAsync($"""
            INSERT INTO "{schema}".audit_log
                (timestamp, event_type, actor, actor_type, resource_type, action, outcome, correlation_id, entry_hash)
            VALUES (now(), 'AdminAction', 'principal', 'System', 'test', 'test', 'Success', '{correlationId}', encode(sha256('{correlationId}'::bytea), 'hex'))
            """);

    private async Task<long> CountNumberedAsync(string schema)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM \"{schema}\".audit_log WHERE chain_seq IS NOT NULL", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<List<string>> ReadRowsAsync(string schema)
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT audit_id || ':' || correlation_id || ':' || coalesce(entry_hash, '') FROM \"{schema}\".audit_log ORDER BY audit_id",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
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
