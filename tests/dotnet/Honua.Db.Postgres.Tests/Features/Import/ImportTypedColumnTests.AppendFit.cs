// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const string WholeNumberPopulation = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"base-1","pop":1}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"name":"base-2","pop":2}}]}
        """;

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendValuesThatDoNotFitWholeNumberColumn_FailsNamingColumnAndKeepsTable()
    {
        var target = await CreateAppendTargetAsync("drift_refused", "places.geojson", WholeNumberPopulation);
        const string mixed = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"text","pop":"many"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"fraction","pop":1.5}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"digits","pop":"12"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"big","pop":12345678901234567890}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"plain","pop":7}}]}
            """;

        var appended = await target.AppendAsync("next.geojson", mixed);

        appended.Success.Should().BeFalse("values that do not fit 'pop' must not be stored as empty");
        appended.ErrorMessage.Should().Contain("'pop'").And.Contain("3 value(s)").And.Contain("'many'").And.Contain("feature 1");
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("2");
        (await ScalarAsync(target, "SELECT data_type FROM information_schema.columns WHERE table_schema = '{1}' AND table_name = '{2}' AND column_name = 'pop'"))
            .Should().Be("bigint");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendDecimalsIntoWholeNumberColumn_WidensColumnAndKeepsEveryValue()
    {
        var target = await CreateAppendTargetAsync("drift_widened", "places.geojson", WholeNumberPopulation);
        const string decimals = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"fraction","pop":1.5}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"digits","pop":"12"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"plain","pop":7}}]}
            """;

        var appended = await target.AppendAsync("next.geojson", decimals);

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        appended.Warnings.Should().ContainSingle(warning => warning.Contains("'pop'", StringComparison.Ordinal)
            && warning.Contains("decimal", StringComparison.Ordinal));
        (await ScalarAsync(target, "SELECT data_type FROM information_schema.columns WHERE table_schema = '{1}' AND table_name = '{2}' AND column_name = 'pop'"))
            .Should().Be("double precision");
        (await ScalarAsync(target, "SELECT sum(pop)::text || '/' || count(pop)::text FROM {0}")).Should().Be("23.5/5");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CsvAppendWithMissingValueMarker_StoresEmptyAndReportsCount()
    {
        var target = await CreateAppendTargetAsync(
            "drift_csv", "base.csv", "name,units,longitude,latitude\nbase-1,10,-157.1,21.3\nbase-2,20,-157.2,21.3\n");

        var appended = await target.AppendAsync(
            "next.csv", "name,units,longitude,latitude\nna,n/a,-157.3,21.3\nfraction,2.5,-157.4,21.3\nplain,30,-157.5,21.3\n");

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        appended.Warnings.Should().Contain(warning => warning.Contains("'units'", StringComparison.Ordinal)
            && warning.Contains("'n/a'", StringComparison.Ordinal));
        (await ScalarAsync(target, "SELECT sum(units)::text || '/' || count(units)::text || '/' || count(*)::text FROM {0}"))
            .Should().Be("62.5/4/5");
    }

    private Task<AppendTarget> CreateAppendTargetAsync(string logicalName, string fileName, string content)
        => CreateAppendTargetAsync(new AppendTargetSource(logicalName, fileName, content));

    private async Task<AppendTarget> CreateAppendTargetAsync(AppendTargetSource source)
    {
        var (logicalName, fileName, content) = source;
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        await InstallImportFunctionsAsync();
        var schemas = ImportTestSchemaConfiguration.WithOperational(schema);
        if (source.MetadataCatalogSql is not null)
        {
            var metadataSchema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
            await using var catalog = fixture.DataSource.CreateCommand(
                string.Format(CultureInfo.InvariantCulture, source.MetadataCatalogSql, metadataSchema, schema));
            await catalog.ExecuteNonQueryAsync();
            schemas = schemas with { MetadataSchema = metadataSchema };
        }

        var provider = new TestConnectionProvider(fixture.DataSource, schema);
        var target = new AppendTarget(
            new StreamingFileImportService(
                provider,
                new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
                new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
                new NoopPerformanceMonitor(),
                NullLogger<StreamingFileImportService>.Instance,
                limits: source.Limits,
                schemaConfiguration: schemas),
            schema,
            logicalName);
        var created = await target.AppendAsync(fileName, content);
        created.Success.Should().BeTrue(created.ErrorMessage);
        target.PhysicalTable = created.PhysicalTableName!;
        return target;
    }

    private async Task<string?> ScalarAsync(AppendTarget target, string sqlFormat)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Format(
            CultureInfo.InvariantCulture, sqlFormat, $"\"{target.Schema}\".\"{target.PhysicalTable}\"", target.Schema, target.PhysicalTable);
        return await command.ExecuteScalarAsync() as string;
    }

    private sealed record AppendTargetSource(string LogicalName, string FileName, string Content)
    {
        public string? MetadataCatalogSql { get; init; }

        public ImportLimits? Limits { get; init; }
    }

    private sealed record AppendTarget(StreamingFileImportService Service, string Schema, string LogicalName)
    {
        public string PhysicalTable { get; set; } = string.Empty;

        public Task<ImportResult> AppendAsync(string fileName, string content, string? appendOnceId = null)
            => LoadAsync(new LoadInput { Mode = ImportLoadMode.Append, FileName = fileName, Content = content, AppendOnceId = appendOnceId });

        public Task<ImportResult> LoadAsync(ImportLoadMode mode, string fileName, string content)
            => LoadAsync(new LoadInput { Mode = mode, FileName = fileName, Content = content });

        private async Task<ImportResult> LoadAsync(LoadInput input)
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input.Content));
            return await Service.ImportFileAsync(new ImportRequest
            {
                FileStream = stream,
                FileName = input.FileName,
                TableName = LogicalName,
                TargetSchema = Schema,
                SourceSrid = 4326,
                TargetSrid = 4326,
                LoadMode = input.Mode,
                AppendOnceId = input.AppendOnceId,
                KeyColumns = input.Mode == ImportLoadMode.Upsert ? ["name"] : []
            });
        }

        private sealed record LoadInput
        {
            public required ImportLoadMode Mode { get; init; }

            public required string FileName { get; init; }

            public required string Content { get; init; }

            public string? AppendOnceId { get; init; }
        }
    }
}
