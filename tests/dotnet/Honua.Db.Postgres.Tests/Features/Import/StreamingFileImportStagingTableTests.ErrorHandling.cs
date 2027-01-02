// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class StreamingFileImportStagingTableTests
{
    [IntegrationTest]
    public async Task ImportFileAsync_SwapStagingCommitParticipantRollsBackTransaction_PreservesOriginalException()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("swap_rollback_guard");
        try
        {
            await EnsureImportFunctionsAsync();
            await SeedOverwriteGuardTargetAsync(schema);
            await MarkImporterOwnedAsync(schema, OverwriteGuardPhysicalTable);

            var (result, logs) = await RunWithCommitParticipantAsync(
                schema,
                ImportLoadMode.Replace,
                async (scope, _) =>
                {
                    await ((NpgsqlTransaction)scope.Transaction).RollbackAsync(CancellationToken.None);
                    throw new ImportTargetExistsException();
                });

            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(ImportValidationErrorCodes.TargetExists);
            logs.Entries.Should().Contain(entry =>
                entry.Level == LogLevel.Warning && entry.Exception is InvalidOperationException);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ImportFileAsync_AppendStagingCommitParticipantDisposesTransaction_PreservesOriginalException()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("append_rollback_guard");
        try
        {
            await EnsureImportFunctionsAsync();
            await SeedOverwriteGuardTargetAsync(schema);
            await MarkImporterOwnedAsync(schema, OverwriteGuardPhysicalTable);

            var (result, logs) = await RunWithCommitParticipantAsync(
                schema,
                ImportLoadMode.Append,
                async (scope, _) =>
                {
                    await ((NpgsqlTransaction)scope.Transaction).DisposeAsync();
                    throw new ImportTargetExistsException();
                });

            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(ImportValidationErrorCodes.TargetExists);
            logs.Entries.Should().Contain(entry =>
                entry.Level == LogLevel.Warning && entry.Exception is ObjectDisposedException);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ImportFileAsync_DirectBatchDeferredConstraintFailsOnCommit_PreservesPostgresError()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("batch_rollback_guard");
        try
        {
            await EnsureImportFunctionsAsync();
            await SeedOverwriteGuardTargetAsync(schema);
            await InstallDeferredFailureTriggerAsync(schema, OverwriteGuardPhysicalTable);

            var logs = new CapturedImportLogs();
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var service = CreateStreamingServiceWithLogger(provider, schema, logs.Logger);
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(PointGeoJson));

            var result = await service.ImportFileAsync(new ImportRequest
            {
                FileStream = stream,
                FileName = "points.geojson",
                TableName = OverwriteGuardLogicalTable,
                TargetSchema = schema,
                SourceSrid = 4326,
                TargetSrid = 4326,
                LoadMode = ImportLoadMode.Append,
            });

            result.Success.Should().BeFalse();
            result.ErrorMessage.Should().Contain("SQL state 23514");
            logs.Entries.Should().Contain(entry =>
                entry.Level == LogLevel.Warning && entry.Exception is InvalidOperationException);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ImportFileAsync_BeforeLoadRowCountTimesOut_CompletesImportWithTargetChangeUnset()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("slow_before_count");
        var roleName = $"honua_slow_cnt_{Guid.NewGuid():N}"[..28];
        try
        {
            await EnsureImportFunctionsAsync();
            await SeedOverwriteGuardTargetAsync(schema);
            await MarkImporterOwnedAsync(schema, OverwriteGuardPhysicalTable);
            await ConfigureSlowSelectPolicyAsync(schema, OverwriteGuardPhysicalTable, roleName);

            var result = await ImportWithRoleStatementTimeoutAsync(schema, roleName, "500ms");

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.FeatureCount.Should().Be(2);
            result.TargetChange.Should().BeNull();
            await AssertLiveRowCountAsync(schema, OverwriteGuardPhysicalTable, 2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
            await DropSlowCountRoleAsync(roleName);
        }
    }

    private async Task<(ImportResult Result, CapturedImportLogs Logs)> RunWithCommitParticipantAsync(
        string schema,
        ImportLoadMode mode,
        ImportCommitParticipant participant)
    {
        var logs = new CapturedImportLogs();
        var provider = new TestConnectionProvider(fixture.DataSource, schema);
        var service = CreateStreamingServiceWithLogger(provider, schema, logs.Logger);
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(PointGeoJson));
        var result = await service.ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = "points.geojson",
            TableName = OverwriteGuardLogicalTable,
            TargetSchema = schema,
            SourceSrid = 4326,
            TargetSrid = 4326,
            LoadMode = mode,
            CommitParticipant = participant,
        });
        return (result, logs);
    }

    private static StreamingFileImportService CreateStreamingServiceWithLogger(
        IAdoNetDatabaseConnectionProvider provider,
        string schema,
        ILogger<StreamingFileImportService> logger)
        => new(
            provider,
            new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
            new TestFileFormatDetectionService(),
            new NoopPerformanceMonitor(),
            logger,
            ImportLimits.Default,
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));

    private async Task InstallDeferredFailureTriggerAsync(string schema, string tableName)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE FUNCTION "{schema}".fail_deferred_insert()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            BEGIN
                RAISE EXCEPTION 'deferred batch check failed' USING ERRCODE = '23514';
            END;
            $$;
            CREATE CONSTRAINT TRIGGER trg_fail_deferred_insert
            AFTER INSERT ON "{schema}"."{tableName}"
            DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW
            EXECUTE FUNCTION "{schema}".fail_deferred_insert();
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task ConfigureSlowSelectPolicyAsync(string schema, string tableName, string roleName)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE ROLE "{roleName}" NOSUPERUSER NOBYPASSRLS NOLOGIN;
            DO $$
            BEGIN
                EXECUTE format('GRANT CREATE ON DATABASE %I TO %I', current_database(), '{roleName}');
            END $$;
            GRANT USAGE ON SCHEMA honua TO "{roleName}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA honua TO "{roleName}";
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA honua TO "{roleName}";
            ALTER SCHEMA "{schema}" OWNER TO "{roleName}";
            ALTER TABLE "{schema}"."{tableName}" OWNER TO "{roleName}";
            ALTER TABLE "{schema}"."{tableName}" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE "{schema}"."{tableName}" FORCE ROW LEVEL SECURITY;
            CREATE POLICY slow_before_load_count ON "{schema}"."{tableName}"
            FOR SELECT USING (pg_sleep(2.0) IS NOT NULL);
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task DropSlowCountRoleAsync(string roleName)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{roleName}') THEN
                    EXECUTE format('REVOKE CREATE ON DATABASE %I FROM %I', current_database(), '{roleName}');
                    REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA honua FROM "{roleName}";
                    REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA honua FROM "{roleName}";
                    REVOKE USAGE ON SCHEMA honua FROM "{roleName}";
                    DROP ROLE "{roleName}";
                END IF;
            END $$;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<ImportResult> ImportWithRoleStatementTimeoutAsync(
        string schema, string roleName, string timeoutSetting)
    {
        var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Pooling = false,
            Options = $"-c role={roleName} -c statement_timeout={timeoutSetting}"
        };
        await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
        var provider = new TestConnectionProvider(dataSource, schema);
        var service = CreateStreamingServiceWithLogger(provider, schema, NullLogger<StreamingFileImportService>.Instance);
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(PointGeoJson));
        return await service.ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = "points.geojson",
            TableName = OverwriteGuardLogicalTable,
            TargetSchema = schema,
            SourceSrid = 4326,
            TargetSrid = 4326,
            LoadMode = ImportLoadMode.Replace,
        });
    }

    private async Task AssertLiveRowCountAsync(string schema, string tableName, int expectedRows)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*)::int FROM \"{schema}\".\"{tableName}\"";
        (await command.ExecuteScalarAsync()).Should().Be(expectedRows);
    }
}
