// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_UpsertWithDuplicateAndNullKeys_UsesShippedBulkUpsertFunction()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        try
        {
            await InstallImportFunctionsAsync();
            var functionDefinition = await ReadBulkUpsertFunctionDefinitionAsync();
            functionDefinition.Should().Contain("WITH ORDINALITY");
            functionDefinition.Should().Contain("ST_TransformPipeline");

            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var service = new StreamingFileImportService(
                provider,
                new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
                new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
                new NoopPerformanceMonitor(),
                NullLogger<StreamingFileImportService>.Instance,
                schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));

            var created = await ImportIntoAsync(service, schema, "places", """
                {"type":"FeatureCollection","features":[
                  {"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4,37.8]},"properties":{"name":"Alpha","population":1}}]}
                """, ImportLoadMode.Replace, []);

            await ExecuteShippedBulkUpsertBatchAsync(schema, created.PhysicalTableName!);

            var rows = await ReadNameAndPopulationRowsAsync(schema, created.PhysicalTableName!);
            rows.Should().BeEquivalentTo([(Name: (string?)"Alpha", Population: 3L), (Name: null, Population: 30L), (Name: null, Population: 40L)]);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task ExecuteShippedBulkUpsertBatchAsync(string schema, string table)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var keyCommand = connection.CreateCommand();
        keyCommand.CommandText = "SELECT honua.ensure_import_upsert_key(@schema_name, @table_name, ARRAY['name'])";
        keyCommand.Parameters.AddWithValue("schema_name", schema);
        keyCommand.Parameters.AddWithValue("table_name", table);
        await keyCommand.ExecuteNonQueryAsync();

        await using var upsertCommand = connection.CreateCommand();
        upsertCommand.CommandText = """
            SELECT processed_count
            FROM honua.bulk_upsert_import_features(
                @schema_name,
                @table_name,
                ARRAY[NULL::bytea, NULL::bytea, NULL::bytea, NULL::bytea],
                ARRAY[4326, 4326, 4326, 4326],
                4326,
                ARRAY[
                    '{"name":"Alpha","population":2}'::jsonb,
                    '{"name":"Alpha","population":3}'::jsonb,
                    '{"name":null,"population":30}'::jsonb,
                    '{"name":null,"population":40}'::jsonb
                ],
                ARRAY['name'])
            """;
        upsertCommand.Parameters.AddWithValue("schema_name", schema);
        upsertCommand.Parameters.AddWithValue("table_name", table);
        var processed = (int)(await upsertCommand.ExecuteScalarAsync())!;
        processed.Should().Be(3);
    }

    private async Task<string> ReadBulkUpsertFunctionDefinitionAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT pg_get_functiondef(
                'honua.bulk_upsert_import_features(text,text,bytea[],integer[],integer,jsonb[],text[],integer,text)'::regprocedure)
            """;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task<List<(string? Name, long Population)>> ReadNameAndPopulationRowsAsync(string schema, string table)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""SELECT properties->>'name', (properties->>'population')::bigint FROM "{schema}"."{table}" ORDER BY id""";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string?, long)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1)));
        }

        return rows;
    }
}
