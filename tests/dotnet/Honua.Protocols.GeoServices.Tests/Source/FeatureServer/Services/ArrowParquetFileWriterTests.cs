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
        var managed = await WriteManagedAsync(batch, new ArrowParquetWriteOptions(), buffered: false, maxRows: 5);
        var reference = WriteWithArrowWriter(batch);

        DescribeColumns(managed).Should().Equal(DescribeColumns(reference));
    }

    [UnitTest]
    public async Task WriteRecordBatch_ArrowReaderRestoresTheDeclaredSchemaAndValues()
    {
        using var batch = BuildBatch(rows: 7);
        var payload = await WriteManagedAsync(batch, new ArrowParquetWriteOptions(), buffered: false, maxRows: 7);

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
        var payload = await WriteManagedAsync(batch, new ArrowParquetWriteOptions { RowsPerRowGroup = 4 }, buffered: true, maxRows: 9);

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
        await using (var writer = await ArrowParquetFileWriter.CreateAsync(stream, Schema, new ArrowParquetWriteOptions { RowsPerRowGroup = 4 }, CancellationToken.None))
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
        var options = new ArrowParquetWriteOptions { RowsPerRowGroup = 100, MaxBufferedValueBytes = bytesPerBatch * 3 };
        using var stream = new MemoryStream();
        await using (var writer = await ArrowParquetFileWriter.CreateAsync(stream, Schema, options, CancellationToken.None))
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
        var payload = await WriteManagedAsync(batch, new ArrowParquetWriteOptions(), buffered: false, maxRows: 2);

        RowGroupLengths(payload).Should().Equal(2, 2, 1);
    }

    [UnitTest]
    public async Task WriteRecordBatch_Zstd_CompressesEveryColumnChunk()
    {
        using var batch = BuildBatch(rows: 3);
        var payload = await WriteManagedAsync(batch, new ArrowParquetWriteOptions { CompressWithZstd = true }, buffered: false, maxRows: 3);

        using var file = new ParquetFileReader(new MemoryStream(payload));
        using var rowGroup = file.RowGroup(0);
        Enumerable.Range(0, rowGroup.MetaData.NumColumns)
            .Select(column => rowGroup.MetaData.GetColumnChunkMetaData(column).Compression)
            .Should().AllBeEquivalentTo(Compression.Zstd);
    }

    [UnitTest]
    public async Task WriteRecordBatch_NoRows_WritesAReadableFileWithTheSchema()
    {
        var payload = await WriteManagedAsync(null, new ArrowParquetWriteOptions(), buffered: false, maxRows: 1);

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

    private static async Task<byte[]> WriteManagedAsync(RecordBatch? batch, ArrowParquetWriteOptions options, bool buffered, int maxRows)
    {
        using var stream = new MemoryStream();
        await using (var writer = await ArrowParquetFileWriter.CreateAsync(stream, Schema, options, CancellationToken.None))
        {
            if (batch is not null)
            {
                await (buffered
                    ? writer.WriteBufferedRecordBatchAsync(batch, CancellationToken.None)
                    : writer.WriteRecordBatchAsync(batch, maxRows, CancellationToken.None));
            }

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

    private static StructArray BboxArray(StructType type, int rows, DoubleArray.Builder[] bounds, ArrowBuffer.BitmapBuilder validity)
        => new(type, rows, bounds.Select(bound => (IArrowArray)bound.Build()).ToArray(), validity.Build(), rows > 0 ? 1 : 0);

    // Row 0 carries a null in every nullable column; row 1 a present bbox with one absent bound.
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned RecordBatch owns its column arrays and every caller disposes it.")]
    private static RecordBatch BuildBatch(int rows)
    {
        var ids = new Int64Array.Builder();
        var small = new Int16Array.Builder();
        var count = new Int32Array.Builder();
        var ratio = new FloatArray.Builder();
        var amount = new DoubleArray.Builder();
        var active = new BooleanArray.Builder();
        var opened = new Date32Array.Builder();
        var shiftStart = new Int64Array.Builder();
        var updated = new TimestampArray.Builder(new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc));
        var name = new StringArray.Builder();
        var geometry = new BinaryArray.Builder();
        var bounds = Enumerable.Range(0, 4).Select(_ => new DoubleArray.Builder()).ToArray();
        var bboxValidity = new ArrowBuffer.BitmapBuilder();
        for (var row = 0; row < rows; row++)
        {
            ids.Append(row + 1);
            if (row == 0)
            {
                small.AppendNull();
                count.AppendNull();
                ratio.AppendNull();
                amount.AppendNull();
                active.AppendNull();
                opened.AppendNull();
                shiftStart.AppendNull();
                updated.AppendNull();
                name.AppendNull();
                geometry.AppendNull();
                foreach (var bound in bounds)
                {
                    bound.AppendNull();
                }

                bboxValidity.Append(false);
                continue;
            }

            small.Append((short)(-row * 100));
            count.Append(row * 1000);
            ratio.Append(row / 3f);
            amount.Append(row * 1.25);
            active.Append(row % 2 == 0);
            opened.Append(new DateOnly(2026, 1, 1).AddDays(row));
            shiftStart.Append((row * 3_600_000_000L) + 123_456);
            updated.Append(new DateTimeOffset(2026, 12, 10, row, 30, 15, TimeSpan.Zero).AddTicks(row * 10));
            name.Append($"feature-{row}-ā");
            geometry.Append([1, 1, 0, 0, 0, (byte)row]);
            for (var bound = 0; bound < bounds.Length; bound++)
            {
                if (row == 1 && bound == 3)
                {
                    bounds[bound].AppendNull();
                }
                else
                {
                    bounds[bound].Append(row + bound);
                }
            }

            bboxValidity.Append(true);
        }

        var shiftValues = shiftStart.Build();
        var bboxType = (StructType)Schema.GetFieldByName("bbox").DataType;
        IArrowArray[] columns =
        [
            ids.Build(), small.Build(), count.Build(), ratio.Build(), amount.Build(), active.Build(), opened.Build(),
            AsMicrosecondTimes(shiftValues),
            updated.Build(), name.Build(), geometry.Build(),
            BboxArray(bboxType, rows, bounds, bboxValidity),
        ];
        return new RecordBatch(Schema, columns, rows);
    }
}
