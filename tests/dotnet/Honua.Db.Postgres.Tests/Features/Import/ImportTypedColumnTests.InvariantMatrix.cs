// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTheory]
    [InlineData("DATE", "12345", "a DATE must be an ISO date")]
    [InlineData("DATE", "2460000.5", "a DATE must be an ISO date")]
    [InlineData("DATE", "X'0102'", "a DATE must be an ISO date")]
    [InlineData("DATETIME", "1700000000", "a DATETIME must be an ISO timestamp")]
    [InlineData("DATETIME", "1700000000.25", "a DATETIME must be an ISO timestamp")]
    [InlineData("DATETIME", "X'DEADBEEF'", "a DATETIME must be an ISO timestamp")]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeoPackageNonTextTemporalCell_FailsOnlyItsRow(
        string declaredType,
        string badSqlLiteral,
        string expectedMessageFragment)
    {
        var imported = await ImportGeoPackageAsync("gpkg_bad_temporal", $"""
            ALTER TABLE sample_layer ADD COLUMN when_col {declaredType};
            UPDATE sample_layer SET when_col = {(declaredType == "DATE" ? "'2024-05-31'" : "'2024-05-31T14:30:00Z'")};
            INSERT INTO sample_layer (geom, name, when_col)
            SELECT geom, 'bad temporal', {badSqlLiteral} FROM sample_layer WHERE id = 1;
            """);

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(1);
        imported.Result.FailedFeatureCount.Should().Be(1);
        imported.Result.ValidationErrors.Should().ContainSingle(
            issue => issue.Code == ImportValidationErrorCodes.SourceFeatureUnreadable
                && issue.FeatureIndex == 1
                && issue.Message.Contains(expectedMessageFragment, StringComparison.Ordinal));
    }

    [IntegrationTheory]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    [InlineData(12001)]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CsvUnicodeBomMatrix_RoundTripsTextInPostgres(int codePage)
    {
        Encoding encoding = codePage switch
        {
            1200 => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            1201 => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            12000 => new UTF32Encoding(bigEndian: false, byteOrderMark: true),
            12001 => new UTF32Encoding(bigEndian: true, byteOrderMark: true),
            _ => throw new ArgumentOutOfRangeException(nameof(codePage))
        };
        var csv = encoding.GetPreamble()
            .Concat(encoding.GetBytes("name,lon,lat\nCafé Peña,-157.8,21.3\n"))
            .ToArray();

        var imported = await ImportAsync("csv_unicode", "unicode.csv", csv);

        imported.Result.FeatureCount.Should().Be(1);
        imported.Result.FailedFeatureCount.Should().Be(0);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""SELECT properties->>'name' FROM "{imported.Schema}"."{imported.Table}" """;
        (await command.ExecuteScalarAsync()).Should().Be("Café Peña");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReplaceWithBadRow_KeepsLiveTargetDropsStagingAndReportsRealCounts()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        await InstallImportFunctionsAsync();
        var service = CreateMatrixService(schema, ImportLimits.Default with { ContinueOnError = true });

        const string goodJson = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"orig-a"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"name":"orig-b"}}]}
            """;
        var initial = await ImportIntoAsync(service, schema, "replace_counts", goodJson, ImportLoadMode.Replace, []);
        initial.FeatureCount.Should().Be(2);

        const string badReplace = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[5,6]},"properties":{"name":"new-a"}},
              {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,1]]]},"properties":{"name":"unclosed"}}]}
            """;
        var replaced = await ImportIntoAsync(
            service, schema, "replace_counts", badReplace, ImportLoadMode.Replace, [], expectedSuccess: false);

        replaced.FeatureCount.Should().Be(0);
        replaced.FailedFeatureCount.Should().Be(1);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var countCmd = connection.CreateCommand();
        countCmd.CommandText = $"""SELECT COUNT(*) FROM "{schema}"."{initial.PhysicalTableName}" """;
        (await countCmd.ExecuteScalarAsync()).Should().Be(2L);
        await using var stagingCmd = connection.CreateCommand();
        stagingCmd.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relname = @staging)
            """;
        stagingCmd.Parameters.AddWithValue("schema", schema);
        stagingCmd.Parameters.AddWithValue("staging", initial.PhysicalTableName + "__staging");
        (await stagingCmd.ExecuteScalarAsync()).Should().Be(false);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CreateValidatedWithBadRow_RefusesCreatesNoTableAndDropsStaging()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        await InstallImportFunctionsAsync();
        var service = CreateMatrixService(schema, ImportLimits.Default with { ContinueOnError = true });

        const string badGeoJson = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"good"}},
              {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,1]]]},"properties":{"name":"unclosed"}}]}
            """;
        var result = await ImportIntoAsync(
            service, schema, "create_validated_bad", badGeoJson, ImportLoadMode.CreateValidated, [], expectedSuccess: false);

        result.FeatureCount.Should().Be(0);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var existsCmd = connection.CreateCommand();
        existsCmd.CommandText = """
            SELECT COUNT(*) FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind IN ('r', 'p')
            """;
        existsCmd.Parameters.AddWithValue("schema", schema);
        (await existsCmd.ExecuteScalarAsync()).Should().Be(0L);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReservedAndCaseCollidingColumns_KeepSystemColumnsAndAllValuesIntact()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},
               "properties":{"objectid":99,"geom":"literal-geom","Value":"upper","value":"lower"}}]}
            """;

        var imported = await ImportAsync("reserved_matrix", "reserved-matrix.geojson", Encoding.UTF8.GetBytes(json));

        imported.Result.FeatureCount.Should().Be(1);
        var columns = await ColumnNamesAsync(imported.Schema, imported.Table);
        columns.Should().Contain(["id", "geometry", "properties", "objectid", "geom"]);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, ST_AsText(geometry), objectid, geom, properties->>'Value', properties->>'value_2'
            FROM "{imported.Schema}"."{imported.Table}"
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(1);
        reader.GetString(1).Should().Be("POINT(10 20)");
        reader.GetInt64(2).Should().Be(99);
        reader.GetString(3).Should().Be("literal-geom");
        reader.GetString(4).Should().Be("upper");
        reader.GetString(5).Should().Be("lower");
    }

    [IntegrationTheory]
    [InlineData("nonseekable.csv", "name,lon,lat\nalpha,-157.8,21.3\nbeta,-157.9,21.4\n")]
    [InlineData("nonseekable.gpx", """<?xml version="1.0" encoding="UTF-8"?><gpx version="1.1"><wpt lat="21.3" lon="-157.8"><name>alpha</name></wpt><wpt lat="21.4" lon="-157.9"><name>beta</name></wpt></gpx>""")]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_NonSeekableStream_ImportsAllFeaturesWithoutClosingCallerStream(
        string fileName,
        string content)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        await InstallImportFunctionsAsync();
        var service = CreateMatrixService(schema, ImportLimits.Default);
        var bytes = Encoding.UTF8.GetBytes(content);
        await using var inner = new MemoryStream(bytes);
        await using var stream = new NonSeekableTrackingStream(inner);

        var result = await service.ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = fileName,
            TableName = "nonseekable_" + Path.GetExtension(fileName).TrimStart('.'),
            TargetSchema = schema,
            SourceSrid = 4326,
            TargetSrid = 4326
        });

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.FeatureCount.Should().Be(2);
        stream.WasDisposed.Should().BeFalse();
    }

    private StreamingFileImportService CreateMatrixService(string schema, ImportLimits limits)
    {
        var provider = new TestConnectionProvider(fixture.DataSource, schema);
        return new StreamingFileImportService(
            provider,
            new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
            new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            limits: limits,
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));
    }

    private sealed class NonSeekableTrackingStream(MemoryStream inner) : Stream
    {
        public bool WasDisposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Close()
        {
            WasDisposed = true;
            base.Close();
        }

        public override ValueTask DisposeAsync()
        {
            WasDisposed = true;
            return base.DisposeAsync();
        }
    }
}
