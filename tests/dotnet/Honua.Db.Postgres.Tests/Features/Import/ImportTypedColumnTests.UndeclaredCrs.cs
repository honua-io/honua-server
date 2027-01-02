// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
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
    private const string WgsDefaultWarning = "No coordinate system was declared, so the coordinates were read as WGS 84";

    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData("data.csv", "name,lon,lat\nAlpha,-157.8,21.3\nBravo,-157.9,21.4\n")]
    [InlineData("data.csv", "name,latitude,longitude\nAlpha,21.3,-157.8\n")]
    [InlineData("data.csv", "name,wkt\nAlpha,POINT (-157.8 21.3)\n")]
    [InlineData("data.tsv", "name\tlon\tlat\nAlpha\t-157.8\t21.3\n")]
    [InlineData("data.txt", "name,lon,lat\nAlpha,-157.8,21.3\n")]
    public async Task ImportFileAsync_LongitudeLatitudeTextWithoutSourceSrid_DefaultsToWgs84WithAWarning(string fileName, string text)
    {
        var imported = await TryImportAsync(new ImportSource("no_srid", fileName, Encoding.UTF8.GetBytes(text)) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.SourceSrid.Should().Be(4326);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith(WgsDefaultWarning, StringComparison.Ordinal));
        (await ReadPointsAsync(imported)).First().Should().Be((-157.8, 21.3));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_TableWithoutCoordinatesOrSourceSrid_Imports()
    {
        var imported = await TryImportAsync(new ImportSource("plain", "plain.csv", Encoding.UTF8.GetBytes("name,value\nA,1\nB,2\n")) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ProjectedCoordinatesWithoutSourceSrid_AreRefusedWithHowToSupplyOne()
    {
        var csv = "name,x,y\nA,6000000.5,2100000.25\n";

        var imported = await TryImportAsync(new ImportSource("feet", "feet.csv", Encoding.UTF8.GetBytes(csv)) { SourceSrid = null });

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorCode.Should().Be(ImportValidationErrorCodes.SourceSridRequired);
        imported.Result.ErrorMessage.Should().Contain("(6000000.5, 2100000.25)").And.Contain("sourceSrid");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ImpossibleRowAfterAThousandDegreeRows_IsRejectedAndTheRestReadAsWgs84()
    {
        var csv = new StringBuilder("name,x,y\n");
        for (var row = 0; row < 1_000; row++)
        {
            csv.Append(CultureInfo.InvariantCulture, $"R{row},-157.8,21.3\n");
        }

        csv.Append("Last,6000000.5,2100000.25\n");

        var imported = await TryImportAsync(new ImportSource("late_feet", "late.csv", Encoding.UTF8.GetBytes(csv.ToString())) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.SourceSrid.Should().Be(4326);
        imported.Result.FeatureCount.Should().Be(1_000);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith(WgsDefaultWarning, StringComparison.Ordinal));
        imported.Result.Warnings.Should().NotContain(warning => warning.Contains("projected coordinate system", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CoordinateRowsBesideEwktRows_AreNotLabelledWithTheEwktSrid()
    {
        const string csv = "name,wkt,lon,lat\nA,SRID=2193;POINT (1740000 5420000),,\nB,,174,-41\n";

        var imported = await TryImportAsync(new ImportSource("ewkt_and_columns", "mixed.csv", Encoding.UTF8.GetBytes(csv)) { SourceSrid = null });

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorCode.Should().Be(ImportValidationErrorCodes.SourceSridHeterogeneous);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeocodedAddressesWithAProjectedSourceSrid_StayInWgs84WithAWarning()
    {
        var options = new CsvImportOptions
        {
            AddressColumn = "address",
            AddressGeocoder = (_, _) => Task.FromResult<CsvGeocodedAddress?>(new CsvGeocodedAddress(-157.8, 21.3)),
        };
        var csv = Encoding.UTF8.GetBytes("name,address\nA,Honolulu Hale\n");

        var imported = await TryImportAsync(new ImportSource("geocoded", "sites.csv", csv) { SourceSrid = 3857, TargetSrid = 4326, CsvOptions = options });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith("sourceSrid 3857 does not apply to geocoded addresses", StringComparison.Ordinal));
        (await ReadPointsAsync(imported)).Should().Equal((-157.8, 21.3));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GmlWithEnvelopeCrsOnly_StoresLongitudeFirst()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml" xmlns:sf="http://example.com/sf">
              <gml:boundedBy><gml:Envelope srsName="urn:ogc:def:crs:EPSG::4326"><gml:lowerCorner>21.3 -157.8</gml:lowerCorner><gml:upperCorner>21.3 -157.8</gml:upperCorner></gml:Envelope></gml:boundedBy>
              <gml:featureMember><sf:Site><sf:name>Honolulu</sf:name><sf:geometry><gml:Point><gml:pos>21.3 -157.8</gml:pos></gml:Point></sf:geometry></sf:Site></gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var imported = await TryImportAsync(new ImportSource("gml_envelope", "sites.gml", Encoding.UTF8.GetBytes(gml)) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        (await ReadPointsAsync(imported)).Should().Equal((-157.8, 21.3));
    }

    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData("csv")]
    [InlineData("wkt")]
    [InlineData("gml")]
    public async Task ImportFileAsync_UndeclaredCrsUpload_ReadsPayloadOnlyOnce(string format)
    {
        const int rowCount = 3_000;
        var (fileName, bytes, csvOptions) = BuildLargeUndeclaredPayload(format, rowCount, projected: false);
        var schema = await fixture.CreateIsolatedSchemaAsync($"SinglePass_{format}");
        await InstallImportFunctionsAsync();
        try
        {
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var service = new StreamingFileImportService(
                provider,
                new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
                new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
                new NoopPerformanceMonitor(),
                NullLogger<StreamingFileImportService>.Instance,
                schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));
            await using var stream = new TailReadCountingStream(bytes);

            var result = await service.ImportFileAsync(new ImportRequest
            {
                FileStream = stream,
                FileName = fileName,
                TableName = $"single_pass_{format}",
                TargetSchema = schema,
                SourceSrid = null,
                CsvOptions = csvOptions,
            });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.FeatureCount.Should().Be(rowCount);
            result.SourceSrid.Should().Be(4326);
            result.Warnings.Should().Contain(warning => warning.StartsWith(WgsDefaultWarning, StringComparison.Ordinal));
            stream.TailReads.Should().Be(1, "the upload must be read past its CRS header only once during the single load pass");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_UndeclaredProjectedUpload_ReadsOnceDropsStagingAndPublishesNothing()
    {
        var (fileName, bytes, csvOptions) = BuildLargeUndeclaredPayload("csv", rowCount: 3_000, projected: true);
        var schema = await fixture.CreateIsolatedSchemaAsync("SinglePass_Projected");
        await InstallImportFunctionsAsync();
        try
        {
            var service = CreateSinglePassImportService(schema);
            await using var stream = new TailReadCountingStream(bytes);
            var result = await service.ImportFileAsync(new ImportRequest
            {
                FileStream = stream,
                FileName = fileName,
                TableName = "single_pass_projected",
                TargetSchema = schema,
                SourceSrid = null,
                CsvOptions = csvOptions,
            });

            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(ImportValidationErrorCodes.SourceSridRequired);
            result.ErrorMessage.Should().Contain("(6000000.5, 2100000.25)").And.Contain("sourceSrid");
            stream.TailReads.Should().Be(1, "projected coordinates must be refused during the single load pass");
            (await CountTablesMatchingAsync(schema, "%single_pass_projected%"))
                .Should().Be(0, "refused import must drop staging and publish nothing");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private StreamingFileImportService CreateSinglePassImportService(string schema, ImportLimits? limits = null)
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

    private async Task<long> CountTablesMatchingAsync(string schema, string pattern)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT count(*) FROM information_schema.tables WHERE table_schema = @schema AND table_name LIKE @pattern";
        check.Parameters.AddWithValue("schema", schema);
        check.Parameters.AddWithValue("pattern", pattern);
        return Convert.ToInt64(await check.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static (string FileName, byte[] Bytes, CsvImportOptions? CsvOptions) BuildLargeUndeclaredPayload(
        string format, int rowCount, bool projected)
    {
        var (x, y) = projected ? (6000000.5, 2100000.25) : (-157.8, 21.3);
        var sb = new StringBuilder();
        if (format == "csv")
        {
            sb.Append("name,x,y\n");
            for (var i = 0; i < rowCount; i++)
            {
                sb.Append(CultureInfo.InvariantCulture, $"row_{i:D5}_padding_for_header_size,{x},{y}\n");
            }

            return ("bulk.csv", Encoding.UTF8.GetBytes(sb.ToString()), new CsvImportOptions { Encoding = "utf-8" });
        }

        if (format == "wkt")
        {
            for (var i = 0; i < rowCount; i++)
            {
                sb.Append(CultureInfo.InvariantCulture, $"POINT ({x:F6} {y:F6})\n");
            }

            return ("bulk.wkt", Encoding.UTF8.GetBytes(sb.ToString()), null);
        }

        sb.Append("""<?xml version="1.0" encoding="UTF-8"?><wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml" xmlns:sf="http://example.com/sf">""");
        for (var i = 0; i < rowCount; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<gml:featureMember><sf:Site><sf:name>row_{i:D5}</sf:name><sf:geometry><gml:Point><gml:pos>{x} {y}</gml:pos></gml:Point></sf:geometry></sf:Site></gml:featureMember>");
        }
        sb.Append("</wfs:FeatureCollection>");
        return ("bulk.gml", Encoding.UTF8.GetBytes(sb.ToString()), null);
    }

    private sealed class TailReadCountingStream(byte[] bytes) : Stream
    {
        private readonly long _tailOffset = bytes.Length - 1;
        private int _position;

        public int TailReads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => bytes.Length;

        public override long Position
        {
            get => _position;
            set => _position = (int)value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var before = _position;
            var toCopy = Math.Min(count, bytes.Length - _position);
            if (toCopy <= 0)
            {
                return 0;
            }

            Array.Copy(bytes, _position, buffer, offset, toCopy);
            _position += toCopy;
            RecordTailRead(before, _position);
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var before = _position;
            var toCopy = Math.Min(buffer.Length, bytes.Length - _position);
            if (toCopy <= 0)
            {
                return ValueTask.FromResult(0);
            }

            bytes.AsSpan(_position, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            RecordTailRead(before, _position);
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => (int)offset,
                SeekOrigin.Current => _position + (int)offset,
                SeekOrigin.End => bytes.Length + (int)offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _position;
        }

        public override void Flush()
        {
            // Read-only stream.
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void RecordTailRead(long before, long after)
        {
            if (before <= _tailOffset && after > _tailOffset)
            {
                TailReads++;
            }
        }
    }

    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData(4326)]
    [InlineData(null)]
    public async Task ImportFileAsync_GmlWithoutSrsNameOrDimension_ReadsTwoDimensionalPositions(int? sourceSrid)
    {
        var imported = await TryImportAsync(
            new ImportSource("gml_line", "line.gml", Encoding.UTF8.GetBytes(GmlLine("-157.8 21.3 -157.7 21.4 -157.6 21.5"))) { SourceSrid = sourceSrid });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(1);
        imported.Result.SourceSrid.Should().Be(4326);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ProjectedGmlWithoutSrsNameOrDimension_IsRefusedWithHowToSupplyASourceSrid()
    {
        var imported = await TryImportAsync(
            new ImportSource("gml_feet", "feet.gml", Encoding.UTF8.GetBytes(GmlLine("6000000 2100000 6000010 2100010 6000020 2100020"))) { SourceSrid = null });

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorCode.Should().Be(ImportValidationErrorCodes.SourceSridRequired);
    }

    private static string GmlLine(string positions) => $"""
        <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:sf="http://example.com/sf">
          <wfs:member><sf:Track><sf:name>A</sf:name><sf:geom><gml:LineString><gml:posList>{positions}</gml:posList></gml:LineString></sf:geom></sf:Track></wfs:member>
        </wfs:FeatureCollection>
        """;
}
