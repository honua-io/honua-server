// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const string TwoPolygons = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},"properties":{"name":"first"}},
          {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[2,2],[3,2],[3,3],[2,2]]]},"properties":{"name":"second"}}]}
        """;

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeometryPassLongerThanTheServingStatementTimeout_CompletesUnderTheImportBudget()
    {
        var target = await CreateAppendTargetAsync("slow_geometry_pass", "first.geojson", TwoPolygons);
        await ScalarAsync(target, """
            CREATE FUNCTION "{1}".outlast_serving_timeout() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN PERFORM pg_sleep(1.5); RETURN NULL; END $$;
            CREATE TRIGGER outlast_serving_timeout AFTER UPDATE OF geometry ON {0}
            FOR EACH STATEMENT EXECUTE FUNCTION "{1}".outlast_serving_timeout()
            """);
        await using var servingDataSource = CreateServingTimeoutDataSource();

        var appended = await WithDataSource(target, servingDataSource).AppendAsync("next.geojson", OnePolygonNamed);

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("3");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_SecondImportOfTheSameTable_WaitsForTheFirstPastTheServingLockTimeout()
    {
        var target = await CreateAppendTargetAsync("queued_import", "first.geojson", TwoPolygons);
        await using var servingDataSource = CreateServingTimeoutDataSource();
        await using var firstImport = await fixture.DataSource.OpenConnectionAsync();
        var lockKey = $"honua.file-import.replace:{target.Schema}.{target.PhysicalTable}";
        await ExecuteAsync(firstImport, "SELECT pg_advisory_lock(hashtextextended(@key, 0))", lockKey);

        var secondImport = WithDataSource(target, servingDataSource).AppendAsync("next.geojson", OnePolygonNamed);
        await WaitUntilAnImportQueuesAsync(firstImport);
        await Task.Delay(TimeSpan.FromSeconds(2));
        await ExecuteAsync(firstImport, "SELECT pg_advisory_unlock(hashtextextended(@key, 0))", lockKey);
        var appended = await secondImport;

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("3");
    }

    private NpgsqlDataSource CreateServingTimeoutDataSource()
    {
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        builder.Options = $"{builder.Options} -c statement_timeout=1s -c lock_timeout=1s".Trim();
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private static AppendTarget WithDataSource(AppendTarget target, NpgsqlDataSource dataSource)
    {
        var provider = new TestConnectionProvider(dataSource, target.Schema);
        var service = new StreamingFileImportService(
            provider,
            new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
            new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(target.Schema));
        return target with { Service = service };
    }

    private static async Task WaitUntilAnImportQueuesAsync(NpgsqlConnection observer)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted)", observer);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await command.ExecuteScalarAsync() is not true)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the second import should be waiting for the import lock");
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, string key)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync();
    }
}
