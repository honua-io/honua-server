// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const string BatchFallbackGeoJson = """
        {
          "type": "FeatureCollection",
          "features": [
            { "type": "Feature", "geometry": { "type": "Point", "coordinates": [1, 2] }, "properties": { "name": "good" } },
            { "type": "Feature", "geometry": { "type": "Point", "coordinates": [3, 4] }, "properties": { "name": "bad" } }
          ]
        }
        """;

    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData("parcels.zip")]
    [InlineData("doc.kmz")]
    public async Task ImportFileAsync_NotAZipArchive_SaysSoInPlainWords(string fileName)
    {
        var imported = await TryImportAsync(new ImportSource("not_zip", fileName, Encoding.UTF8.GetBytes("<kml>not a zip</kml>")));

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorMessage.Should().Be(
            "The file is not a valid zip archive, or it is incomplete. Create the zip again and upload it again.");
    }

    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData("parcels.zip")]
    [InlineData("layers.gpkg")]
    public async Task ImportFileAsync_EmptyFile_SaysTheFileIsEmpty(string fileName)
    {
        var imported = await TryImportAsync(new ImportSource("empty", fileName, []));

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorMessage.Should().Be("The uploaded file is empty.");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_BatchInsertFallbackWithContinueOnError_LogsWarningWithTableJobIdAndException()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("batch_fallback_log");
        const string logicalTable = "fallback_log";
        const string physicalTable = "imported_" + logicalTable;
        try
        {
            await InstallImportFunctionsAsync();
            await CreateCheckedImportTableAsync(schema, physicalTable);

            var logger = new StreamingFileImportStagingTableTests.CapturingImportLogger();
            var result = await RunBatchFallbackImportAsync(schema, logicalTable, logger);

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.FeatureCount.Should().Be(1);
            result.FailedFeatureCount.Should().Be(1);
            AssertBatchFallbackWarningLogged(logger, physicalTable);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task<ImportResult> RunBatchFallbackImportAsync(
        string schema,
        string logicalTable,
        ILogger<StreamingFileImportService> logger)
    {
        var provider = new TestConnectionProvider(fixture.DataSource, schema);
        var service = new StreamingFileImportService(
            provider,
            new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
            new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
            new NoopPerformanceMonitor(),
            logger,
            ImportLimits.Default with { ContinueOnError = true },
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(BatchFallbackGeoJson));
        return await service.ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = "fallback.geojson",
            TableName = logicalTable,
            TargetSchema = schema,
            SourceSrid = 4326,
            TargetSrid = 4326,
            LoadMode = ImportLoadMode.Append,
        });
    }

    private static void AssertBatchFallbackWarningLogged(
        StreamingFileImportStagingTableTests.CapturingImportLogger logger,
        string physicalTable)
    {
        var jobId = logger.StartedJobId();
        jobId.Should().NotBeNullOrWhiteSpace();
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.Exception is PostgresException
            && ((PostgresException)entry.Exception).SqlState == PostgresErrorCodes.CheckViolation
            && entry.Message.Contains(physicalTable, StringComparison.Ordinal)
            && entry.Message.Contains(jobId!, StringComparison.Ordinal));
        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Debug
            && entry.EventId.Id == 7408
            && entry.Exception is PostgresException
            && ((PostgresException)entry.Exception).SqlState == PostgresErrorCodes.CheckViolation);
    }

    private async Task CreateCheckedImportTableAsync(string schema, string physicalTable)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE "{schema}"."{physicalTable}" (
                id SERIAL PRIMARY KEY,
                geometry GEOMETRY(Geometry, 4326),
                properties JSONB,
                created_at TIMESTAMPTZ DEFAULT NOW(),
                CONSTRAINT reject_bad_name CHECK (COALESCE(properties->>'name', '') <> 'bad'));
            """;
        await command.ExecuteNonQueryAsync();
    }
}
