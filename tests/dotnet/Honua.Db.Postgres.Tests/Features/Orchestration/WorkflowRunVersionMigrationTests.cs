// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Orchestration;

[Collection("Database")]
public sealed class WorkflowRunVersionMigrationTests(PostgresFixture fixture)
{
    private const string VersionMigration = "175_AddWorkflowRunRecordVersion.sql";

    [IntegrationTest]
    public async Task Migration_ExistingRunsAndLegacyWrites_PreserveRecordsWithZeroVersion()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(WorkflowRunVersionMigrationTests));
        try
        {
            await CoreMigrationTestFixture.ApplyServerMigrationAsync(fixture, schema, "167_CreateWorkflowStores.sql");
            await WriteLegacyRunAsync(schema, "existing");
            await CoreMigrationTestFixture.ApplyServerMigrationAsync(fixture, schema, VersionMigration);
            await WriteLegacyRunAsync(schema, "new");

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"""
                SELECT run_id, workflow_id, active, created_at, expires_at, record->>'state', record_version
                FROM "{schema}".workflow_runs ORDER BY run_id
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            foreach (var runId in new[] { "existing", "new" })
            {
                (await reader.ReadAsync()).Should().BeTrue();
                reader.GetString(0).Should().Be(runId);
                reader.GetString(1).Should().Be("workflow");
                reader.GetBoolean(2).Should().BeTrue();
                reader.GetDateTime(3).Should().Be(new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc));
                reader.GetDateTime(4).Should().Be(new DateTime(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc));
                reader.GetString(5).Should().Be("running");
                reader.GetInt64(6).Should().Be(0);
            }

            (await reader.ReadAsync()).Should().BeFalse();
            await reader.CloseAsync();
            await WriteLegacyRunAsync(schema, "existing");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Migration_RepeatedApplication_PreservesBigintVersionAndRejectsInvalidVersions()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(WorkflowRunVersionMigrationTests));
        try
        {
            await CoreMigrationTestFixture.ApplyServerMigrationAsync(fixture, schema, "167_CreateWorkflowStores.sql");
            await CoreMigrationTestFixture.ApplyServerMigrationAsync(fixture, schema, VersionMigration);
            await WriteLegacyRunAsync(schema, "versioned");
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"""
                UPDATE "{schema}".workflow_runs SET record_version = @version WHERE run_id = 'versioned'
                RETURNING record_version
                """, connection);
            var version = command.Parameters.Add("version", NpgsqlTypes.NpgsqlDbType.Bigint);
            version.Value = long.MaxValue;
            (await command.ExecuteScalarAsync()).Should().Be(long.MaxValue);

            await CoreMigrationTestFixture.ApplyServerMigrationAsync(fixture, schema, VersionMigration);
            await using var read = new NpgsqlCommand($"""
                SELECT record_version FROM "{schema}".workflow_runs WHERE run_id = 'versioned'
                """, connection);
            (await read.ExecuteScalarAsync()).Should().Be(long.MaxValue);

            version.Value = -1L;
            var negative = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync());
            negative.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            version.Value = DBNull.Value;
            var missing = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync());
            missing.SqlState.Should().Be(PostgresErrorCodes.NotNullViolation);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task WriteLegacyRunAsync(string schema, string runId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO "{schema}".workflow_runs (run_id, workflow_id, active, created_at, expires_at, record)
            VALUES (@id, 'workflow', true, '2026-11-14T00:00:00Z', '2026-11-21T00:00:00Z', @record::jsonb)
            ON CONFLICT (run_id) DO UPDATE SET
                workflow_id = EXCLUDED.workflow_id, active = EXCLUDED.active,
                created_at = EXCLUDED.created_at, expires_at = EXCLUDED.expires_at, record = EXCLUDED.record
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("record", "{\"state\":\"running\"}");
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }
}
