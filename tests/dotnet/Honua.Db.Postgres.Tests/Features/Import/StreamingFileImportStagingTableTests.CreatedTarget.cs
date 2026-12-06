// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class StreamingFileImportStagingTableTests
{
    private const string CreatedTargetLogicalTable = "created_by_import";
    private const string CreatedTargetPhysicalTable = "imported_" + CreatedTargetLogicalTable;

    [IntegrationTheory]
    [InlineData(ImportLoadMode.Append)]
    [InlineData(ImportLoadMode.Upsert)]
    public async Task ImportFileAsync_NewTargetInterruptedAfterCommittedBatch_RemovesTheCreatedTable(ImportLoadMode mode)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("created_interrupt");
        try
        {
            await EnsureImportFunctionsAsync();
            var progress = new InlineImportProgress(value =>
            {
                if (value.BatchesCommitted > 0)
                {
                    throw new IOException("fixture failure after committed batch");
                }
            });
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var service = CreateStreamingService(provider, schema, ImportLimits.Default with { BatchSize = 1 });
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(PointGeoJson));

            var result = await service.ImportFileAsync(CreatedTargetRequest(schema, stream, (mode, "interrupted.geojson")), progress);

            result.Success.Should().BeFalse();
            await AssertCreatedTargetRemovedAsync(schema);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTheory]
    [InlineData(ImportLoadMode.Append)]
    [InlineData(ImportLoadMode.Upsert)]
    public async Task ImportFileAsync_NewTargetWithNoRows_RemovesTheCreatedTableSoCreateOnlyCanRetry(ImportLoadMode mode)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("created_empty");
        try
        {
            await EnsureImportFunctionsAsync();
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var service = CreateStreamingService(provider, schema);
            await using var empty = new MemoryStream(Encoding.UTF8.GetBytes("name,lat,lon\n"));

            var result = await service.ImportFileAsync(CreatedTargetRequest(schema, empty, (mode, "empty.csv")));

            result.Success.Should().BeFalse();
            result.ErrorMessage.Should().Be("No features found in file");
            await AssertCreatedTargetRemovedAsync(schema);

            await using var retry = new MemoryStream(Encoding.UTF8.GetBytes(PointGeoJson));
            var retried = await service.ImportFileAsync(
                CreatedTargetRequest(schema, retry, (ImportLoadMode.CreateOnly, "retry.geojson")));
            retried.Success.Should().BeTrue(retried.ErrorMessage);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static ImportRequest CreatedTargetRequest(
        string schema, Stream stream, (ImportLoadMode Mode, string FileName) source) => new()
        {
            FileStream = stream,
            FileName = source.FileName,
            TableName = CreatedTargetLogicalTable,
            TargetSchema = schema,
            SourceSrid = 4326,
            TargetSrid = 4326,
            LoadMode = source.Mode,
            KeyColumns = source.Mode == ImportLoadMode.Upsert ? ["name"] : []
        };

    private async Task AssertCreatedTargetRemovedAsync(string schema)
    {
        (await TableExistsAsync(schema, CreatedTargetPhysicalTable)).Should().BeFalse();
        (await StagingRelationsAsync(schema)).Should().BeEmpty();
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT count(*) FROM {PostgresSchemaConfiguration.DefaultMetadataSchema}.imported_dataset_spatial_metadata
            WHERE schema_name = @schema AND table_name = @table
            """;
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", CreatedTargetPhysicalTable);
        (await command.ExecuteScalarAsync()).Should().Be(0L);
    }
}
