// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using Apache.Arrow;
using Apache.Arrow.Types;
using FluentAssertions;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.ParquetUnitSupport;
using ParquetSharp;
using TimeUnit = Apache.Arrow.Types.TimeUnit;
using ArrowField = Apache.Arrow.Field;
using ArrowSchema = Apache.Arrow.Schema;
using ParquetSharpFileWriter = ParquetSharp.Arrow.FileWriter;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

// The managed encoder must describe every column exactly as the Arrow C++ writer did: the same Parquet
// physical and logical types, repetition and levels, and the same Arrow schema restored from the footer.
// The Arrow C++ writer stays in the tests as the reference and as an independent reader.
public sealed class ArrowParquetFileWriterTests
{
    private static readonly ArrowSchema Schema = new(
        [
            new ArrowField("objectid", Int64Type.Default, nullable: false),
            new ArrowField("small", Int16Type.Default, nullable: true),
            new ArrowField("count", Int32Type.Default, nullable: true),
            new ArrowField("ratio", FloatType.Default, nullable: true),
            new ArrowField("amount", DoubleType.Default, nullable: true),
            new ArrowField("active", BooleanType.Default, nullable: true),
            new ArrowField("opened", Date32Type.Default, nullable: true),
            new ArrowField("shift_start", new Time64Type(TimeUnit.Microsecond), nullable: true),
            new ArrowField("updated", new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc), nullable: true),
            new ArrowField("name", StringType.Default, nullable: true),
            new ArrowField("geometry", BinaryType.Default, nullable: true,
                [new("ARROW:extension:name", "geoarrow.wkb"), new("ARROW:extension:metadata", "{\"crs\":\"OGC:CRS84\"}")]),
            new ArrowField("bbox", new StructType(
            [
                new ArrowField("xmin", DoubleType.Default, nullable: true),
                new ArrowField("ymin", DoubleType.Default, nullable: true),
                new ArrowField("xmax", DoubleType.Default, nullable: true),
                new ArrowField("ymax", DoubleType.Default, nullable: true),
            ]), nullable: true),
        ],
        new Dictionary<string, string> { ["geo"] = "{\"version\":\"1.1.0\"}" });

    [UnitTest]
    public async Task WriteRecordBatch_EveryWriterColumnType_MatchesTheArrowWriterParquetSchema()
    {
        using var batch = BuildBatch(rows: 5);
        var managed = await WriteManagedAsync(batch, new ArrowParquetWriteOptions { Schema = Schema }, maxRows: 5);
        var reference = WriteWithArrowWriter(batch);

        DescribeColumns(managed).Should().Equal(DescribeColumns(reference));
    }

    [UnitTest]
    public async Task WriteRecordBatch_ArrowReaderRestoresTheDeclaredSchemaAndValues()
    {
        using var batch = BuildBatch(rows: 7);
        var payload = await WriteManagedAsync(batch, new ArrowParquetWriteOptions { Schema = Schema }, maxRows: 7);

        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var restored = await batches.ReadNextRecordBatchAsync();

        restored.Should().NotBeNull();
        DescribeArrowSchema(restored!.Schema).Should().Equal(DescribeArrowSchema(Schema));
        restored.Schema.Metadata.Should().ContainKey("geo").WhoseValue.Should().Be("{\"version\":\"1.1.0\"}");
        Rows(restored).Should().Equal(Rows(batch));
    }

    [UnitTest]
    public async Task ReadAsync_ReturnsTheWrittenBatchesUnchanged()
    {
        using var batch = BuildBatch(rows: 9);
        var payload = await WriteManagedBufferedAsync(batch, new ArrowParquetWriteOptions { Schema = Schema, RowsPerRowGroup = 4 });

        var restored = new List<string>();
        await ArrowParquetFileReader.ForEachRowGroupAsync(new MemoryStream(payload), group =>
        {
            DescribeArrowSchema(group.Schema).Should().Equal(DescribeArrowSchema(Schema));
            restored.AddRange(Rows(group));
            return Task.CompletedTask;
        }, CancellationToken.None);

        restored.Should().Equal(Rows(batch));
    }

    [UnitTest]
    public async Task WriteBufferedRecordBatch_SplitsRowsIntoConfiguredRowGroups()
    {
        using var first = BuildBatch(rows: 5);
        using var second = BuildBatch(rows: 6);
        using var stream = new MemoryStream();
        await using (var writer = await ArrowParquetFileWriter.CreateAsync(stream, new ArrowParquetWriteOptions { Schema = Schema, RowsPerRowGroup = 4 }, CancellationToken.None))
        {
            await writer.WriteBufferedRecordBatchAsync(first, CancellationToken.None);
            await writer.WriteBufferedRecordBatchAsync(second, CancellationToken.None);
            await writer.CloseAsync(CancellationToken.None);
        }

        RowGroupLengths(stream.ToArray()).Should().Equal(4, 4, 3);
    }

    [UnitTest]
    public async Task WriteBufferedRecordBatch_ClosesTheRowGroupOnceBufferedValuesReachTheByteLimit()
    {
        // Each two-row batch holds one null row and one row of string and binary values.
        using var batch = BuildBatch(rows: 2);
        var bytesPerBatch = VariableLengthBytes(batch, row: 1);
        var options = new ArrowParquetWriteOptions { Schema = Schema, RowsPerRowGroup = 100, MaxBufferedValueBytes = bytesPerBatch * 3 };
        using var stream = new MemoryStream();
        await using (var writer = await ArrowParquetFileWriter.CreateAsync(stream, options, CancellationToken.None))
        {
            for (var write = 0; write < 5; write++)
            {
                await writer.WriteBufferedRecordBatchAsync(batch, CancellationToken.None);
            }

            await writer.CloseAsync(CancellationToken.None);
        }

        RowGroupLengths(stream.ToArray()).Should().Equal(6, 4);
    }

    [UnitTest]
    public async Task WriteRecordBatch_EachCallWritesItsOwnRowGroupsOfAtMostMaxRows()
    {
        using var batch = BuildBatch(rows: 5);
        var payload = await WriteManagedAsync(batch, new ArrowParquetWriteOptions { Schema = Schema }, maxRows: 2);

        RowGroupLengths(payload).Should().Equal(2, 2, 1);
    }

    [UnitTest]
    public async Task WriteRecordBatch_Zstd_CompressesEveryColumnChunk()
    {
        using var batch = BuildBatch(rows: 3);
        var payload = await WriteManagedAsync(batch, new ArrowParquetWriteOptions { Schema = Schema, CompressWithZstd = true }, maxRows: 3);

        using var file = new ParquetFileReader(new MemoryStream(payload));
        using var rowGroup = file.RowGroup(0);
        Enumerable.Range(0, rowGroup.MetaData.NumColumns)
            .Select(column => rowGroup.MetaData.GetColumnChunkMetaData(column).Compression)
            .Should().AllBeEquivalentTo(Compression.Zstd);
    }

    [UnitTest]
    public async Task WriteRecordBatch_NoRows_WritesAReadableFileWithTheSchema()
    {
        var payload = await WriteManagedAsync(null, new ArrowParquetWriteOptions { Schema = Schema }, maxRows: 1);

        using var reader = ArrowParquetTestReader.Open(payload);
        DescribeArrowSchema(reader.Schema).Should().Equal(DescribeArrowSchema(Schema));
        reader.NumRowGroups.Should().Be(0);
    }

    private static long VariableLengthBytes(RecordBatch batch, int row)
        => batch.Arrays.OfType<BinaryArray>().Sum(values => (long)values.GetBytes(row).Length);

    private static List<long> RowGroupLengths(byte[] payload)
    {
        using var file = new ParquetFileReader(new MemoryStream(payload));
        var lengths = new List<long>();
        for (var group = 0; group < file.FileMetaData.NumRowGroups; group++)
        {
            using var rowGroup = file.RowGroup(group);
            lengths.Add(rowGroup.MetaData.NumRows);
        }

        return lengths;
    }

    private static Task<byte[]> WriteManagedAsync(RecordBatch? batch, ArrowParquetWriteOptions options, int maxRows)
        => WriteWithManagedWriterAsync(options, writer => batch is null
            ? Task.CompletedTask
            : writer.WriteRecordBatchAsync(batch, maxRows, CancellationToken.None));

    private static Task<byte[]> WriteManagedBufferedAsync(RecordBatch batch, ArrowParquetWriteOptions options)
        => WriteWithManagedWriterAsync(options, writer => writer.WriteBufferedRecordBatchAsync(batch, CancellationToken.None));

    private static async Task<byte[]> WriteWithManagedWriterAsync(
        ArrowParquetWriteOptions options, Func<ArrowParquetFileWriter, Task> write)
    {
        using var stream = new MemoryStream();
        await using (var writer = await ArrowParquetFileWriter.CreateAsync(stream, options, CancellationToken.None))
        {
            await write(writer);
            await writer.CloseAsync(CancellationToken.None);
        }

        return stream.ToArray();
    }

    private static byte[] WriteWithArrowWriter(RecordBatch batch)
    {
        using var stream = new MemoryStream();
        using var builder = new ParquetSharp.Arrow.ArrowWriterPropertiesBuilder();
        using (var arrowProperties = builder.StoreSchema().Build())
        using (var writer = new ParquetSharpFileWriter(stream, Schema, arrowProperties: arrowProperties))
        {
            writer.WriteRecordBatch(batch);
            writer.Close();
        }

        return stream.ToArray();
    }

    private static List<string> DescribeColumns(byte[] payload)
    {
        using var file = new ParquetFileReader(new MemoryStream(payload));
        var schema = file.FileMetaData.Schema;
        return Enumerable.Range(0, schema.NumColumns).Select(index =>
        {
            var column = schema.Column(index);
            using var path = column.Path;
            using var logicalType = column.LogicalType;
            return string.Join('|', path.ToDotString(), column.PhysicalType, DescribeLogicalType(logicalType),
                column.MaxDefinitionLevel, column.MaxRepetitionLevel, column.SchemaNode.Repetition);
        }).ToList();
    }

    // The managed writer also annotates INT32 and INT64 columns as signed 32- and 64-bit integers, which
    // is what those physical types already mean, so the annotation is read as no annotation.
    private static string DescribeLogicalType(LogicalType logicalType) => logicalType switch
    {
        IntLogicalType { IsSigned: true, BitWidth: 32 or 64 } => LogicalTypeEnum.None.ToString(),
        TimestampLogicalType timestamp => $"timestamp({timestamp.TimeUnit},utc={timestamp.IsAdjustedToUtc})",
        TimeLogicalType time => $"time({time.TimeUnit},utc={time.IsAdjustedToUtc})",
        IntLogicalType integer => $"int({integer.BitWidth},signed={integer.IsSigned})",
        _ => logicalType.Type.ToString(),
    };

    private static List<string> DescribeArrowSchema(ArrowSchema schema)
        => schema.FieldsList.Select(DescribeField).ToList();

    private static string DescribeField(ArrowField field)
    {
        var type = field.DataType switch
        {
            TimestampType timestamp => $"timestamp[{timestamp.Unit},{timestamp.Timezone}]",
            Time64Type time => $"time64[{time.Unit}]",
            StructType structType => $"struct<{string.Join(',', structType.Fields.Select(DescribeField))}>",
            var other => other.Name,
        };
        var metadata = field.Metadata is null ? string.Empty
            : string.Join(';', field.Metadata.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}={entry.Value}"));
        return $"{field.Name}:{type}:{field.IsNullable}:{metadata}";
    }

    private static List<string> Rows(RecordBatch batch)
        => Enumerable.Range(0, batch.Length)
            .Select(row => string.Join('|', Enumerable.Range(0, batch.ColumnCount).Select(column => Cell(batch.Column(column), row))))
            .ToList();

    private static string Cell(IArrowArray array, int row) => array.IsNull(row) ? "null" : array switch
    {
        Int64Array values => $"{values.GetValue(row)}",
        Int16Array values => $"{values.GetValue(row)}",
        Int32Array values => $"{values.GetValue(row)}",
        FloatArray values => $"{values.GetValue(row):R}",
        DoubleArray values => $"{values.GetValue(row):R}",
        BooleanArray values => $"{values.GetValue(row)}",
        Date32Array values => $"{values.GetValue(row)}",
        Time64Array values => $"{values.GetValue(row)}",
        TimestampArray values => $"{values.GetValue(row)}",
        StringArray values => values.GetString(row),
        BinaryArray values => Convert.ToHexString(values.GetBytes(row)),
        StructArray values => "{" + string.Join(',', values.Fields.Select(child => Cell(child, row))) + "}",
        _ => throw new NotSupportedException(array.GetType().Name),
    };

    private static Time64Array AsMicrosecondTimes(Int64Array values)
        => new(new Time64Type(TimeUnit.Microsecond), values.ValueBuffer, values.NullBitmapBuffer, values.Length, values.NullCount, values.Offset);

    // Row 0 carries a null in every nullable column; row 1 a present bbox with one absent bound.
    private static RecordBatch BuildBatch(int rows)
    {
        var columns = new SampleColumns();
        for (var row = 0; row < rows; row++)
        {
            if (row == 0)
            {
                columns.AppendNullRow(row);
            }
            else
            {
                columns.AppendRow(row);
            }
        }

        return columns.Build(rows);
    }

    private sealed class SampleColumns
    {
        private readonly Int64Array.Builder _ids = new();
        private readonly Int16Array.Builder _small = new();
        private readonly Int32Array.Builder _count = new();
        private readonly FloatArray.Builder _ratio = new();
        private readonly DoubleArray.Builder _amount = new();
        private readonly BooleanArray.Builder _active = new();
        private readonly Date32Array.Builder _opened = new();
        private readonly Int64Array.Builder _shiftStart = new();
        private readonly TimestampArray.Builder _updated = new(new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc));
        private readonly StringArray.Builder _name = new();
        private readonly BinaryArray.Builder _geometry = new();
        private readonly DoubleArray.Builder[] _bounds = Enumerable.Range(0, 4).Select(_ => new DoubleArray.Builder()).ToArray();
        private readonly ArrowBuffer.BitmapBuilder _bboxValidity = new();

        public void AppendNullRow(int row)
        {
            _ids.Append(row + 1);
            _small.AppendNull();
            _count.AppendNull();
            _ratio.AppendNull();
            _amount.AppendNull();
            _active.AppendNull();
            _opened.AppendNull();
            _shiftStart.AppendNull();
            _updated.AppendNull();
            _name.AppendNull();
            _geometry.AppendNull();
            foreach (var bound in _bounds)
            {
                bound.AppendNull();
            }

            _bboxValidity.Append(false);
        }

        public void AppendRow(int row)
        {
            _ids.Append(row + 1);
            _small.Append((short)(-row * 100));
            _count.Append(row * 1000);
            _ratio.Append(row / 3f);
            _amount.Append(row * 1.25);
            _active.Append(row % 2 == 0);
            _opened.Append(new DateOnly(2026, 1, 1).AddDays(row));
            _shiftStart.Append((row * 3_600_000_000L) + 123_456);
            _updated.Append(new DateTimeOffset(2026, 12, 10, row, 30, 15, TimeSpan.Zero).AddTicks(row * 10));
            _name.Append($"feature-{row}-ā");
            _geometry.Append([1, 1, 0, 0, 0, (byte)row]);
            for (var bound = 0; bound < _bounds.Length; bound++)
            {
                if (row == 1 && bound == 3)
                {
                    _bounds[bound].AppendNull();
                }
                else
                {
                    _bounds[bound].Append(row + bound);
                }
            }

            _bboxValidity.Append(true);
        }

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned RecordBatch owns its column arrays and every caller disposes it.")]
        public RecordBatch Build(int rows)
        {
            IArrowArray[] columns =
            [
                _ids.Build(), _small.Build(), _count.Build(), _ratio.Build(), _amount.Build(), _active.Build(), _opened.Build(),
                AsMicrosecondTimes(_shiftStart.Build()),
                _updated.Build(), _name.Build(), _geometry.Build(),
                BuildBbox(rows),
            ];
            return new RecordBatch(Schema, columns, rows);
        }

        private StructArray BuildBbox(int rows)
            => new((StructType)Schema.GetFieldByName("bbox").DataType, rows,
                _bounds.Select(bound => (IArrowArray)bound.Build()).ToArray(), _bboxValidity.Build(), rows > 0 ? 1 : 0);
    }
}
