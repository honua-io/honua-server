// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using ConvertedType = Parquet.Meta.ConvertedType;
using SchemaElement = Parquet.Meta.SchemaElement;

namespace Honua.Core.Features.FileImport.Services;

// Writes the values of one leaf read through ParquetNetCompatibleFooter.WithPhysicalValues: decimals,
// times and timestamps arrive as their physical integers or bytes and are formatted from the
// annotations of the original schema element.
internal sealed class GeoParquetNestedScalarWriter
{
    private const long MillisecondsPerSecond = 1_000;
    private const long MicrosecondsPerSecond = 1_000_000;
    private const long NanosecondsPerSecond = 1_000_000_000;
    private const long NanosecondsPerTick = 100;
    private const long SecondsPerDay = 86_400;
    private const long MinUnixSeconds = -62_135_596_800L;
    private const long MaxUnixSeconds = 253_402_300_799L;
    private const int MaxDecimalPrecision = 1000;

    private static readonly double _bitsPerDecimalDigit = Math.Log2(10);

    private readonly (int Precision, int Scale)? _decimal;
    private readonly long? _timestampUnitsPerSecond;
    private readonly string _timestampSuffix;
    private readonly long? _timeUnitsPerSecond;
    private readonly bool _isJson;
    private readonly bool _isFixedLengthBinary;

    internal GeoParquetNestedScalarWriter(SchemaElement annotated)
    {
        var logical = annotated.LogicalType;
        if (logical?.DECIMAL is { } decimalType)
        {
            _decimal = (decimalType.Precision, decimalType.Scale);
        }
        else if (annotated.ConvertedType == ConvertedType.DECIMAL)
        {
            _decimal = (annotated.Precision ?? 0, annotated.Scale ?? 0);
        }
        _timestampUnitsPerSecond = logical?.TIMESTAMP is { } timestamp
            ? UnitsPerSecond(timestamp.Unit)
            : ConvertedUnitsPerSecond(annotated.ConvertedType, ConvertedType.TIMESTAMP_MILLIS, ConvertedType.TIMESTAMP_MICROS);
        _timestampSuffix = logical?.TIMESTAMP?.IsAdjustedToUTC == true
            || (logical?.TIMESTAMP is null && annotated.ConvertedType is ConvertedType.TIMESTAMP_MILLIS or ConvertedType.TIMESTAMP_MICROS)
            ? "Z"
            : string.Empty;
        _timeUnitsPerSecond = logical?.TIME is { } time
            ? UnitsPerSecond(time.Unit)
            : ConvertedUnitsPerSecond(annotated.ConvertedType, ConvertedType.TIME_MILLIS, ConvertedType.TIME_MICROS);
        _isJson = logical?.JSON is not null || annotated.ConvertedType == ConvertedType.JSON;
        _isFixedLengthBinary = annotated.Type == Parquet.Meta.Type.FIXED_LEN_BYTE_ARRAY;
    }

    internal void Write(Utf8JsonWriter writer, Array values, int index)
    {
        if (_decimal is { } declared)
        {
            writer.WriteRawValue(FormatDecimal(UnscaledDecimal(values, index), declared), skipInputValidation: false);
        }
        else if (_timestampUnitsPerSecond is { } timestampUnits)
        {
            writer.WriteStringValue(FormatTimestamp(((long[])values)[index], timestampUnits) + _timestampSuffix);
        }
        else if (_timeUnitsPerSecond is { } timeUnits)
        {
            writer.WriteStringValue(FormatTime(values is int[] millis ? millis[index] : ((long[])values)[index], timeUnits));
        }
        else if (_isFixedLengthBinary)
        {
            throw new NotSupportedException("GeoParquet nested attribute contains a fixed-length binary value type that cannot yet be preserved losslessly.");
        }
        else
        {
            WritePhysical(writer, values, index);
        }
    }

    internal string? ReadText(Array values, int index) => values switch
    {
        string?[] strings => strings[index],
        byte[]?[] bytes when _isJson => Encoding.UTF8.GetString(bytes[index]!),
        _ => null
    };

    // Switches on the element type code: the runtime treats same-sized signed and unsigned integer
    // arrays as interchangeable, so a pattern such as "is long[]" also matches a ulong[].
    private void WritePhysical(Utf8JsonWriter writer, Array values, int index)
    {
        if (ReadText(values, index) is { } text)
        {
            writer.WriteStringValue(text);
            return;
        }
        switch (Type.GetTypeCode(values.GetType().GetElementType()))
        {
            case TypeCode.Boolean: writer.WriteBooleanValue(((bool[])values)[index]); break;
            case TypeCode.SByte: writer.WriteNumberValue(((sbyte[])values)[index]); break;
            case TypeCode.Byte: writer.WriteNumberValue(((byte[])values)[index]); break;
            case TypeCode.Int16: writer.WriteNumberValue(((short[])values)[index]); break;
            case TypeCode.UInt16: writer.WriteNumberValue(((ushort[])values)[index]); break;
            case TypeCode.Int32: writer.WriteNumberValue(((int[])values)[index]); break;
            case TypeCode.UInt32: writer.WriteNumberValue(((uint[])values)[index]); break;
            case TypeCode.Int64: writer.WriteNumberValue(((long[])values)[index]); break;
            case TypeCode.UInt64: writer.WriteNumberValue(((ulong[])values)[index]); break;
            case TypeCode.Single: WriteSingle(writer, ((float[])values)[index]); break;
            case TypeCode.Double: WriteDouble(writer, ((double[])values)[index]); break;
            case TypeCode.DateTime:
                writer.WriteStringValue(FormatTimestamp(((DateTime[])values)[index].Ticks - DateTime.UnixEpoch.Ticks, TimeSpan.TicksPerSecond));
                break;
            default:
                WriteObject(writer, values, index);
                break;
        }
    }

    private static void WriteSingle(Utf8JsonWriter writer, float value)
    {
        if (float.IsFinite(value))
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            writer.WriteStringValue(value.ToString("R", CultureInfo.InvariantCulture));
        }
    }

    private static void WriteDouble(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            writer.WriteStringValue(value.ToString("R", CultureInfo.InvariantCulture));
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, Array values, int index)
    {
        switch (values)
        {
            case byte[]?[] value: writer.WriteBase64StringValue(value[index]); break;
            case DateOnly[] value: writer.WriteStringValue(value[index].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); break;
            default:
                throw new NotSupportedException("GeoParquet nested attribute contains a Parquet value type that cannot yet be preserved losslessly.");
        }
    }

    private static BigInteger UnscaledDecimal(Array values, int index) => Type.GetTypeCode(values.GetType().GetElementType()) switch
    {
        TypeCode.Int32 => ((int[])values)[index],
        TypeCode.Int64 => ((long[])values)[index],
        _ when values is byte[]?[] bytes => new BigInteger(bytes[index], isUnsigned: false, isBigEndian: true),
        _ => throw new InvalidDataException("GeoParquet decimal column has an unsupported physical type.")
    };

    private static string FormatDecimal(BigInteger unscaled, (int Precision, int Scale) declared)
    {
        if (declared.Precision <= 0 ||
            declared.Precision > MaxDecimalPrecision ||
            declared.Scale < 0 ||
            declared.Scale > declared.Precision)
        {
            throw new InvalidDataException("GeoParquet decimal column has an invalid precision or scale.");
        }

        var magnitude = BigInteger.Abs(unscaled);
        if (magnitude.GetBitLength() > Math.Ceiling(declared.Precision * _bitsPerDecimalDigit)
            || magnitude >= BigInteger.Pow(10, declared.Precision))
        {
            throw new InvalidDataException("GeoParquet decimal value does not fit its declared precision and scale.");
        }

        var digits = magnitude.ToString(CultureInfo.InvariantCulture);
        var sign = unscaled.Sign < 0 ? "-" : string.Empty;
        if (declared.Scale == 0)
        {
            return sign + digits;
        }
        var padded = digits.PadLeft(declared.Scale + 1, '0');
        return sign + padded[..^declared.Scale] + "." + padded[^declared.Scale..];
    }

    private static long? ConvertedUnitsPerSecond(ConvertedType? converted, ConvertedType millis, ConvertedType micros)
    {
        if (converted == millis)
        {
            return MillisecondsPerSecond;
        }
        return converted == micros ? MicrosecondsPerSecond : null;
    }

    private static long UnitsPerSecond(Parquet.Meta.TimeUnit unit)
    {
        if (unit.MILLIS is not null)
        {
            return MillisecondsPerSecond;
        }
        if (unit.MICROS is not null)
        {
            return MicrosecondsPerSecond;
        }
        return unit.NANOS is not null
            ? NanosecondsPerSecond
            : throw new NotSupportedException("GeoParquet temporal unit is not supported.");
    }

    private static string FormatTimestamp(long value, long unitsPerSecond)
    {
        var seconds = Math.DivRem(value, unitsPerSecond, out var fraction);
        if (fraction < 0)
        {
            seconds--;
            fraction += unitsPerSecond;
        }
        if (seconds is < MinUnixSeconds or > MaxUnixSeconds)
        {
            throw new InvalidDataException("GeoParquet timestamp value is out of range.");
        }
        var prefix = DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var nanoseconds = fraction * (NanosecondsPerSecond / unitsPerSecond);
        return prefix + "." + nanoseconds.ToString("D9", CultureInfo.InvariantCulture);
    }

    // Millisecond times keep the seven fractional digits of TimeOnly's round-trip format; finer units keep nine.
    private static string FormatTime(long value, long unitsPerSecond)
    {
        if (value < 0 || value >= SecondsPerDay * unitsPerSecond)
        {
            throw new InvalidDataException("GeoParquet time value is outside one day.");
        }
        var seconds = Math.DivRem(value, unitsPerSecond, out var fraction);
        var prefix = TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(seconds)).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var nanoseconds = fraction * (NanosecondsPerSecond / unitsPerSecond);
        return prefix + "." + (unitsPerSecond == MillisecondsPerSecond
            ? (nanoseconds / NanosecondsPerTick).ToString("D7", CultureInfo.InvariantCulture)
            : nanoseconds.ToString("D9", CultureInfo.InvariantCulture));
    }
}
