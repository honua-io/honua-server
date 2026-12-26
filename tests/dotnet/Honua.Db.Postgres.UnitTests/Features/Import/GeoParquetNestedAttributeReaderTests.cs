// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Apache.Arrow;
using Apache.Arrow.Types;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Parquet;
using Parquet.Schema;
using ArrowField = Apache.Arrow.Field;
using ParquetDataColumn = Parquet.Data.DataColumn;

namespace Honua.Db.Postgres.Tests.Features.Import;

// Arrow C export takes over the buffers of every exported array, so the Arrow fixtures here are not
// disposed after they are written.
#pragma warning disable CA2000

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoParquetNestedAttributeReaderTests
{
    [UnitTest]
    public async Task ReadRowGroupAsync_StructWithNullChildAndNullStruct_KeepsThemDistinct()
    {
        var name = new DataField<string>("name", true);
        var count = new DataField<int?>("count");
        await using var stream = await WriteParquetNetAsync(
            new ParquetSchema(new StructField("value", name, count)),
            new ParquetDataColumn(name, new[] { "a" }, definitionLevels: [2, 0, 1], repetitionLevels: null),
            new ParquetDataColumn(count, System.Array.Empty<int>(), definitionLevels: [1, 0, 1], repetitionLevels: null));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal("{\"name\":\"a\",\"count\":null}", null, "{\"name\":null,\"count\":null}");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_ListWithNullsAndEmptyList_PreservesElementsAndEmptiness()
    {
        var element = new DataField<int?>("element");
        await using var stream = await WriteParquetNetAsync(
            new ParquetSchema(new ListField("value", element)),
            new ParquetDataColumn(element, new[] { 1, 2 }, definitionLevels: [3, 2, 3, 1, 0, 2], repetitionLevels: [0, 1, 1, 0, 0, 0]));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal("[1,null,2]", "[]", null, "[null]");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_ArrowWrittenListWithNullsAndEmptyList_PreservesElementsAndEmptiness()
    {
        var elements = new Int32Array.Builder().Append(1).AppendNull().Append(2).AppendNull().Build();
        var offsets = new ArrowBuffer.Builder<int>().Append(0).Append(3).Append(3).Append(3).Append(4).Build();
        var validity = new ArrowBuffer.BitmapBuilder().Append(true).Append(true).Append(false).Append(true).Build();
        var list = new ListArray(new ListType(Int32Type.Default), 4, offsets, elements, validity, nullCount: 1);
        await using var stream = WriteArrowColumn(list);

        var values = await ReadValuesAsync(stream);

        values.Should().Equal("[1,null,2]", "[]", null, "[null]");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_ListOfStructs_PreservesNullStructsAndNullChildren()
    {
        var name = new DataField<string>("name", true);
        var rank = new DataField<int?>("rank");
        await using var stream = await WriteParquetNetAsync(
            new ParquetSchema(new ListField("value", new StructField("element", name, rank))),
            new ParquetDataColumn(name, new[] { "a" }, definitionLevels: [4, 3, 2, 1, 0], repetitionLevels: [0, 1, 1, 0, 0]),
            new ParquetDataColumn(rank, new[] { 1, 2 }, definitionLevels: [4, 4, 2, 1, 0], repetitionLevels: [0, 1, 1, 0, 0]));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal("[{\"name\":\"a\",\"rank\":1},{\"name\":null,\"rank\":2},null]", "[]", null);
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_Map_WritesStringKeyedObjects()
    {
        var key = new DataField<string>("key", false);
        var value = new DataField<int?>("value");
        await using var stream = await WriteParquetNetAsync(
            new ParquetSchema(new MapField("value", key, value)),
            new ParquetDataColumn(key, new[] { "a", "b" }, definitionLevels: [2, 2, 1, 0], repetitionLevels: [0, 1, 0, 0]),
            new ParquetDataColumn(value, new[] { 1 }, definitionLevels: [3, 2, 1, 0], repetitionLevels: [0, 1, 0, 0]));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal("{\"a\":1,\"b\":null}", "{}", null);
    }

    [UnitTheory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public async Task ReadRowGroupAsync_ListOfOutOfRangeTimestamps_ThrowsInvalidData(long rawTimestamp)
    {
        var raw = new ArrowBuffer.Builder<long>().Append(rawTimestamp).Build();
        var badElements = new TimestampArray(
            new ArrayData(new TimestampType(TimeUnit.Millisecond, "UTC"), 1, 0, 0, [ArrowBuffer.Empty, raw]));
        var offsets = new ArrowBuffer.Builder<int>().Append(0).Append(1).Build();
        var list = new ListArray(new ListType(new TimestampType(TimeUnit.Millisecond, "UTC")), 1, offsets, badElements, ArrowBuffer.Empty, nullCount: 0);
        await using var stream = WriteArrowColumn(list);

        var act = () => ReadValuesAsync(stream);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_MapWithDuplicateKeys_Rejects()
    {
        var key = new DataField<string>("key", false);
        var value = new DataField<int?>("value");
        await using var stream = await WriteParquetNetAsync(
            new ParquetSchema(new MapField("value", key, value)),
            new ParquetDataColumn(key, new[] { "a", "a" }, definitionLevels: [2, 2], repetitionLevels: [0, 1]),
            new ParquetDataColumn(value, new[] { 1, 2 }, definitionLevels: [3, 3], repetitionLevels: [0, 1]));

        var act = () => ReadValuesAsync(stream);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*duplicate keys*");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_ThirtyTwoNestedStructs_AreRead()
    {
        await using var stream = await NestedStructsAsync(32);

        var values = await ReadValuesAsync(stream);

        values.Should().ContainSingle().Which.Should().EndWith("{\"leaf\":7}" + new string('}', 31));
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_ThirtyThreeNestedStructs_AreRefused()
    {
        await using var stream = await NestedStructsAsync(33);

        var act = () => ReadValuesAsync(stream);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*depth of 32*");
    }

    [UnitTheory]
    [InlineData(TimeUnit.Millisecond, 1_700_000_000_123L, "2023-11-14T22:13:20.123000000")]
    [InlineData(TimeUnit.Microsecond, 1_700_000_000_123_456L, "2023-11-14T22:13:20.123456000")]
    [InlineData(TimeUnit.Nanosecond, 1_700_000_000_123_456_789L, "2023-11-14T22:13:20.123456789")]
    public async Task ReadRowGroupAsync_Timestamps_KeepUnitPrecisionAndMarkUtcAdjustedValues(
        TimeUnit unit, long value, string expected)
    {
        var expectedBeforeEpoch = unit switch
        {
            TimeUnit.Millisecond => "1969-12-31T23:59:59.999000000",
            TimeUnit.Microsecond => "1969-12-31T23:59:59.999999000",
            _ => "1969-12-31T23:59:59.999999999",
        };
        foreach (var (timezone, suffix) in new[] { ("UTC", "Z"), ("Pacific/Honolulu", "Z"), (string.Empty, string.Empty) })
        {
            var type = new TimestampType(unit, timezone);
            var buffer = new ArrowBuffer.Builder<long>().Append(value).Append(-1).Build();
            var timestamps = new TimestampArray(type, buffer, ArrowBuffer.Empty, 2, 0, 0);
            await using var stream = WriteArrowColumn(Struct(("at", timestamps)));

            var values = await ReadValuesAsync(stream);

            values.Should().Equal($"{{\"at\":\"{expected}{suffix}\"}}", $"{{\"at\":\"{expectedBeforeEpoch}{suffix}\"}}");
        }
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_TimesAndDates_KeepTheirFormats()
    {
        var millis = new Time32Array(new Time32Type(TimeUnit.Millisecond),
            new ArrowBuffer.Builder<int>().Append(45_296_789).Build(), ArrowBuffer.Empty, 1, 0, 0);
        var micros = new Time64Array(new Time64Type(TimeUnit.Microsecond),
            new ArrowBuffer.Builder<long>().Append(45_296_789_012L).Build(), ArrowBuffer.Empty, 1, 0, 0);
        var nanos = new Time64Array(new Time64Type(TimeUnit.Nanosecond),
            new ArrowBuffer.Builder<long>().Append(45_296_789_012_345L).Build(), ArrowBuffer.Empty, 1, 0, 0);
        var date = new Date32Array.Builder().Append(new DateTime(2023, 11, 14)).Build();
        await using var stream = WriteArrowColumn(Struct(("millis", millis), ("micros", micros), ("nanos", nanos), ("date", date)));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal(
            "{\"millis\":\"12:34:56.7890000\",\"micros\":\"12:34:56.789012000\",\"nanos\":\"12:34:56.789012345\",\"date\":\"2023-11-14\"}");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_FixedLengthDecimals_WriteExactJsonNumbers()
    {
        var decimals = new Decimal128Array.Builder(new Decimal128Type(38, 10))
            .Append(12345678901234567.0123456789m).Append(-0.05m).Append(0m).Build();
        await using var stream = WriteArrowColumn(Struct(("amount", decimals)));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal(
            "{\"amount\":12345678901234567.0123456789}", "{\"amount\":-0.0500000000}", "{\"amount\":0.0000000000}");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_IntegerBackedDecimals_WriteExactJsonNumbers()
    {
        var small = new DecimalDataField("small", 9, 2);
        var large = new DecimalDataField("large", 18, 4);
        await using var stream = await WriteParquetNetAsync(
            new ParquetSchema(new StructField("value", small, large)),
            new ParquetDataColumn(small, new[] { 1.5m, -123.45m }, definitionLevels: [1, 1], repetitionLevels: null),
            new ParquetDataColumn(large, new[] { 12345678901234.5678m, -0.0001m }, definitionLevels: [1, 1], repetitionLevels: null));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal(
            "{\"small\":1.50,\"large\":12345678901234.5678}", "{\"small\":-123.45,\"large\":-0.0001}");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_ScalarKinds_WriteJsonPrimitives()
    {
        var flag = new BooleanArray.Builder().Append(true).Build();
        var blob = new BinaryArray.Builder().Append(new byte[] { 1, 2 }).Build();
        var text = new StringArray.Builder().Append("x").Build();
        var ratio = new DoubleArray.Builder().Append(1.5).Build();
        var count = new UInt64Array.Builder().Append(ulong.MaxValue).Build();
        var level = new UInt8Array.Builder().Append(byte.MaxValue).Build();
        await using var stream = WriteArrowColumn(
            Struct(("flag", flag), ("blob", blob), ("text", text), ("ratio", ratio), ("count", count), ("level", level)));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal(
            "{\"flag\":true,\"blob\":\"AQI=\",\"text\":\"x\",\"ratio\":1.5,\"count\":18446744073709551615,\"level\":255}");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_NonFiniteFloatsAndDoubles_AreKeptAsText()
    {
        var f = new FloatArray.Builder()
            .Append(float.NaN).Append(float.PositiveInfinity).Append(float.NegativeInfinity).Append(1.5f).Build();
        var d = new DoubleArray.Builder()
            .Append(double.NaN).Append(double.PositiveInfinity).Append(double.NegativeInfinity).Append(2.5).Build();
        await using var stream = WriteArrowColumn(Struct(("f", f), ("d", d)));

        var values = await ReadValuesAsync(stream);

        values.Should().Equal(
            "{\"f\":\"NaN\",\"d\":\"NaN\"}",
            "{\"f\":\"Infinity\",\"d\":\"Infinity\"}",
            "{\"f\":\"-Infinity\",\"d\":\"-Infinity\"}",
            "{\"f\":1.5,\"d\":2.5}");
    }

    [UnitTest]
    public async Task ReadRowGroupAsync_ColumnDataOverMemoryLimit_Rejects()
    {
        var element = new DataField<int?>("element");
        await using var stream = await WriteParquetNetAsync(
            new ParquetSchema(new ListField("value", element)),
            new ParquetDataColumn(element, new[] { 1, 2 }, definitionLevels: [3, 3], repetitionLevels: [0, 1]));

        var act = () => ReadValuesAsync(stream, new ImportLimits { MaxMemoryBytes = 1 });

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*ImportLimits.MaxMemoryBytes*");
    }

    private static Task<MemoryStream> NestedStructsAsync(int structCount)
    {
        var leaf = new DataField<int>("leaf", false);
        Parquet.Schema.Field field = leaf;
        for (var level = structCount - 1; level >= 0; level--)
        {
            field = new StructField(level == 0 ? "value" : $"level{level}", field);
        }

        return WriteParquetNetAsync(
            new ParquetSchema(field),
            new ParquetDataColumn(leaf, new[] { 7 }, definitionLevels: [structCount], repetitionLevels: null));
    }

    private static async Task<string?[]> ReadValuesAsync(Stream stream, ImportLimits? limits = null)
    {
        var columns = await GeoParquetNestedAttributeReader.ReadRowGroupAsync(
            stream, ["value"], 0, limits ?? new ImportLimits(), CancellationToken.None);
        return [.. columns["value"].Select(value => value?.GetRawText())];
    }

    private static async Task<MemoryStream> WriteParquetNetAsync(ParquetSchema schema, params ParquetDataColumn[] columns)
    {
        var stream = new MemoryStream();
        using (var writer = await ParquetWriter.CreateAsync(schema, stream))
        {
            using var rowGroup = writer.CreateRowGroup();
            foreach (var column in columns)
            {
                await rowGroup.WriteColumnAsync(column);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private static StructArray Struct(params (string Name, IArrowArray Values)[] children)
    {
        var type = new StructType([.. children.Select(child => new ArrowField(child.Name, child.Values.Data.DataType, true))]);
        return new StructArray(type, children[0].Values.Length, [.. children.Select(child => child.Values)], ArrowBuffer.Empty);
    }

    private static MemoryStream WriteArrowColumn(IArrowArray values)
    {
        var schema = new Schema.Builder().Field(new ArrowField("value", values.Data.DataType, true)).Build();
        var stream = new MemoryStream();
        var batch = new RecordBatch(schema, [values], values.Length);
        var exportAttempted = false;
        try
        {
            using var writer = new ParquetSharp.Arrow.FileWriter(stream, schema, leaveOpen: true);
            // Export invalidates the batch even when it fails; only dispose before an attempt.
            exportAttempted = true;
            writer.WriteRecordBatch(batch);
            writer.Close();
        }
        finally
        {
            if (!exportAttempted)
            {
                batch.Dispose();
            }
        }
        stream.Position = 0;
        return stream;
    }
}
