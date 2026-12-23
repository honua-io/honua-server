// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Apache.Arrow;
using Apache.Arrow.Types;
using Parquet;
using Parquet.Schema;
using Array = System.Array;
using ArrowField = Apache.Arrow.Field;

namespace Honua.Infrastructure.Services;

// The Arrow column types the GeoParquet writer produces and the Parquet types Arrow writers give them:
// signed integers, floats, booleans, UTF-8 text, binary, DATE, TIME(MICROS) and TIMESTAMP(MICROS),
// adjusted to UTC when the Arrow type carries a time zone. Any other Arrow type is refused.
internal static class ArrowParquetTypes
{
    public static readonly ParquetOptions Options = new() { UseDateOnlyTypeForDates = true };

    private static readonly int UnixEpochDayNumber = DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;

    public static LeafColumn LeafFor(ArrowField field)
    {
        var name = field.Name;
        var nullable = field.IsNullable;
        return field.DataType switch
        {
            Int16Type => new ValueColumn<short>(new DataField(name, typeof(short), nullable),
                (a, i) => ((Int16Array)a).GetValue(i), values => Build(new Int16Array.Builder(), values)),
            Int32Type => new ValueColumn<int>(new DataField(name, typeof(int), nullable),
                (a, i) => ((Int32Array)a).GetValue(i), values => Build(new Int32Array.Builder(), values)),
            Int64Type => new ValueColumn<long>(new DataField(name, typeof(long), nullable),
                (a, i) => ((Int64Array)a).GetValue(i), values => Build(new Int64Array.Builder(), values)),
            FloatType => new ValueColumn<float>(new DataField(name, typeof(float), nullable),
                (a, i) => ((FloatArray)a).GetValue(i), values => Build(new FloatArray.Builder(), values)),
            DoubleType => new ValueColumn<double>(new DataField(name, typeof(double), nullable),
                (a, i) => ((DoubleArray)a).GetValue(i), values => Build(new DoubleArray.Builder(), values)),
            Decimal128Type { Precision: >= 1 and <= 28 } decimalType when decimalType.Scale >= 0 && decimalType.Scale <= decimalType.Precision =>
                CreateDecimalLeaf(field, decimalType),
            BooleanType => new ValueColumn<bool>(new DataField(name, typeof(bool), nullable),
                (a, i) => ((BooleanArray)a).GetValue(i), BuildBoolean),
            Date32Type => new ValueColumn<DateOnly>(new DataField(name, typeof(DateOnly), nullable),
                (a, i) => ((Date32Array)a).GetValue(i) is { } days ? DateOnly.FromDayNumber(UnixEpochDayNumber + days) : null,
                BuildDate32),
            Time64Type { Unit: TimeUnit.Microsecond } time => new ValueColumn<TimeSpan>(
                new TimeSpanDataField(name, TimeSpanFormat.MicroSeconds, nullable) { IsAdjustedToUTC = false },
                (a, i) => ((Time64Array)a).GetValue(i) is { } micros ? TimeSpan.FromTicks(micros * TimeSpan.TicksPerMicrosecond) : null,
                values => BuildTime64(time, values)),
            TimestampType { Unit: TimeUnit.Microsecond } timestamp => CreateTimestampLeaf(field, timestamp),
            StringType => new ReferenceColumn<string>(new DataField(name, typeof(string), nullable),
                (a, i) => ((StringArray)a).GetString(i), BuildString),
            BinaryType => new ReferenceColumn<byte[]>(new DataField(name, typeof(byte[]), nullable),
                (a, i) => a.IsNull(i) ? null : ((BinaryArray)a).GetBytes(i).ToArray(), BuildBinary),
            _ => throw new NotSupportedException($"Arrow type '{field.DataType.Name}' of column '{name}' has no Parquet encoding."),
        };
    }

    private static ValueColumn<decimal> CreateDecimalLeaf(ArrowField field, Decimal128Type decimalType)
        => new(
            new DecimalDataField(field.Name, decimalType.Precision, decimalType.Scale, forceByteArrayEncoding: false, isNullable: field.IsNullable),
            (a, i) => ((Decimal128Array)a).GetValue(i),
            values => BuildDecimal128(decimalType, values));

    private static ValueColumn<DateTime> CreateTimestampLeaf(ArrowField field, TimestampType timestamp)
        => new(
            new DateTimeDataField(field.Name, DateTimeFormat.Timestamp, !string.IsNullOrEmpty(timestamp.Timezone),
                DateTimeTimeUnit.Micros, field.IsNullable),
            (a, i) => ((TimestampArray)a).GetValue(i) is { } micros
                ? new DateTime(DateTime.UnixEpoch.Ticks + (micros * TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc)
                : null,
            values => BuildTimestamp(timestamp, values));

    // One Arrow leaf column buffered as CLR values between Arrow and Parquet.
    public abstract class LeafColumn(DataField field)
    {
        public DataField Field { get; } = field;

        public abstract int Count { get; }

        public abstract void Append(IArrowArray array, int row);

        public abstract void AppendNull();

        public abstract bool IsNull(int index);

        // Every buffered value, nulls included, as the CLR array Parquet.Net writes for a flat column.
        public abstract Array TakeAll();

        // Only the non-null values, for a nested column written with explicit definition levels.
        public abstract Array TakeDefined();

        public abstract void AppendParquet(Array data);

        public abstract IArrowArray BuildArrow();
    }

    private sealed class ValueColumn<T>(DataField field, Func<IArrowArray, int, T?> read, Func<List<T?>, IArrowArray> build)
        : LeafColumn(field)
        where T : struct
    {
        private readonly List<T?> _values = [];

        public override int Count => _values.Count;

        public override void Append(IArrowArray array, int row) => _values.Add(read(array, row));

        public override void AppendNull() => _values.Add(null);

        public override bool IsNull(int index) => _values[index] is null;

        public override Array TakeAll()
        {
            Array result = Field.IsNullable ? _values.ToArray() : _values.Select(value => value!.Value).ToArray();
            _values.Clear();
            return result;
        }

        public override Array TakeDefined()
        {
            var result = _values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
            _values.Clear();
            return result;
        }

        public override void AppendParquet(Array data)
        {
            switch (data)
            {
                case T?[] nullable:
                    _values.AddRange(nullable);
                    break;
                case T[] values:
                    _values.AddRange(values.Select(value => (T?)value));
                    break;
                default:
                    throw new InvalidDataException($"Parquet column '{Field.Name}' holds {data.GetType().Name}, not {typeof(T).Name}.");
            }
        }

        public override IArrowArray BuildArrow()
        {
            var array = build(_values);
            _values.Clear();
            return array;
        }
    }

    private sealed class ReferenceColumn<T>(DataField field, Func<IArrowArray, int, T?> read, Func<List<T?>, IArrowArray> build)
        : LeafColumn(field)
        where T : class
    {
        private readonly List<T?> _values = [];

        public override int Count => _values.Count;

        public override void Append(IArrowArray array, int row) => _values.Add(read(array, row));

        public override void AppendNull() => _values.Add(null);

        public override bool IsNull(int index) => _values[index] is null;

        public override Array TakeAll()
        {
            var result = _values.ToArray();
            _values.Clear();
            return result;
        }

        public override Array TakeDefined()
        {
            var result = _values.Where(value => value is not null).ToArray();
            _values.Clear();
            return result;
        }

        public override void AppendParquet(Array data)
        {
            if (data is not T?[] values)
            {
                throw new InvalidDataException($"Parquet column '{Field.Name}' holds {data.GetType().Name}, not {typeof(T).Name}.");
            }

            _values.AddRange(values);
        }

        public override IArrowArray BuildArrow()
        {
            var array = build(_values);
            _values.Clear();
            return array;
        }
    }

    private static IArrowArray Build<T, TArray, TBuilder>(PrimitiveArrayBuilder<T, TArray, TBuilder> builder, List<T?> values)
        where T : struct, IEquatable<T>
        where TArray : IArrowArray
        where TBuilder : PrimitiveArrayBuilder<T, TArray, TBuilder>
    {
        foreach (var value in values)
        {
            if (value is { } present)
            {
                builder.Append(present);
            }
            else
            {
                builder.AppendNull();
            }
        }

        return builder.Build();
    }

    private static Decimal128Array BuildDecimal128(Decimal128Type type, List<decimal?> values)
    {
        var builder = new Decimal128Array.Builder(type);
        foreach (var value in values)
        {
            if (value is { } present)
            {
                builder.Append(present);
            }
            else
            {
                builder.AppendNull();
            }
        }

        return builder.Build();
    }

    private static BooleanArray BuildBoolean(List<bool?> values)
    {
        var builder = new BooleanArray.Builder();
        foreach (var value in values)
        {
            if (value is { } present)
            {
                builder.Append(present);
            }
            else
            {
                builder.AppendNull();
            }
        }

        return builder.Build();
    }

    private static Date32Array BuildDate32(List<DateOnly?> values)
    {
        var builder = new Date32Array.Builder();
        foreach (var value in values)
        {
            if (value is { } present)
            {
                builder.Append(present);
            }
            else
            {
                builder.AppendNull();
            }
        }

        return builder.Build();
    }

    private static Time64Array BuildTime64(Time64Type type, List<TimeSpan?> values)
    {
        var data = (Int64Array)Build(new Int64Array.Builder(), values.Select(value => value is { } time ? time.Ticks / TimeSpan.TicksPerMicrosecond : (long?)null).ToList());
        return new Time64Array(type, data.ValueBuffer, data.NullBitmapBuffer, data.Length, data.NullCount, data.Offset);
    }

    private static TimestampArray BuildTimestamp(TimestampType type, List<DateTime?> values)
    {
        var micros = (Int64Array)Build(new Int64Array.Builder(), values
            .Select(value => value is { } instant ? (UtcTicks(instant) - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond : (long?)null)
            .ToList());
        return new TimestampArray(type, micros.ValueBuffer, micros.NullBitmapBuffer, micros.Length, micros.NullCount, micros.Offset);
    }

    // Parquet.Net reads TIMESTAMP values without a kind; they are instants since the Unix epoch.
    private static long UtcTicks(DateTime instant) => instant.Kind == DateTimeKind.Local ? instant.ToUniversalTime().Ticks : instant.Ticks;

    private static StringArray BuildString(List<string?> values)
    {
        var builder = new StringArray.Builder();
        foreach (var value in values)
        {
            if (value is null)
            {
                builder.AppendNull();
            }
            else
            {
                builder.Append(value);
            }
        }

        return builder.Build();
    }

    private static BinaryArray BuildBinary(List<byte[]?> values)
    {
        var builder = new BinaryArray.Builder();
        foreach (var value in values)
        {
            if (value is null)
            {
                builder.AppendNull();
            }
            else
            {
                builder.Append(value.AsSpan());
            }
        }

        return builder.Build();
    }
}
