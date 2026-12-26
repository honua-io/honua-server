// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Types;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Services;

public static partial class GeoParquetFeatureWriter
{
    private static bool IsNumericSqlType(string sqlType)
        => sqlType.StartsWith("numeric", StringComparison.OrdinalIgnoreCase)
            || sqlType.StartsWith("decimal", StringComparison.OrdinalIgnoreCase);

    private static string FormatDecimalSqlType(MetadataV2Field field)
        => field.Precision is { } precision
            ? (field.Scale is { } scale
                ? string.Create(CultureInfo.InvariantCulture, $"NUMERIC({precision},{scale})")
                : string.Create(CultureInfo.InvariantCulture, $"NUMERIC({precision})"))
            : "NUMERIC";

    private static IArrowType MapNumericArrowType(string sqlType)
        => ParseNumericPrecisionAndScale(sqlType) is { Precision: >= 1 and <= 28 } spec
            && spec.Scale >= 0
            && spec.Scale <= spec.Precision
            ? new Decimal128Type(spec.Precision, spec.Scale)
            : new StringType();

    private static (int Precision, int Scale)? ParseNumericPrecisionAndScale(string sqlType)
    {
        var open = sqlType.IndexOf('(');
        var close = sqlType.IndexOf(')');
        if (open < 0 || close <= open + 1)
        {
            return null;
        }

        var args = sqlType.AsSpan(open + 1, close - open - 1).Trim();
        var comma = args.IndexOf(',');
        if (comma < 0)
        {
            return int.TryParse(args, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wholePrecision)
                ? (wholePrecision, 0)
                : null;
        }

        return int.TryParse(args[..comma].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var precision)
            && int.TryParse(args[(comma + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var scale)
            ? (precision, scale)
            : null;
    }

    private static IArrowArray BuildNumericAttributeArray(
        ImmutableArray<Feature> features,
        (string FieldName, string SqlType) column,
        ILogger? logger = null)
        => MapNumericArrowType(column.SqlType) is Decimal128Type decimalType
            ? BuildDecimal128AttributeArray(features, (column.FieldName, decimalType), logger)
            : BuildNumericTextAttributeArray(features, column.FieldName, logger);

    private static Decimal128Array BuildDecimal128AttributeArray(
        ImmutableArray<Feature> features,
        (string FieldName, Decimal128Type Type) column,
        ILogger? logger = null)
    {
        var builder = new Decimal128Array.Builder(column.Type);
        ForEachAttribute(features, column.FieldName, v => AppendDecimalValue(builder, column.Type, v), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static void AppendDecimalValue(Decimal128Array.Builder builder, Decimal128Type targetType, object value)
    {
        if (value is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } || IsNonFiniteDecimalValue(value))
        {
            builder.AppendNull();
            return;
        }

        if (ConvertToDecimal(value) is not { } parsed)
        {
            throw new InvalidOperationException(
                $"GeoParquet export cannot encode value of type '{value.GetType().Name}' into a DECIMAL column without losing exactness.");
        }

        if (!FitsDecimalType(parsed, targetType))
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"GeoParquet export value '{parsed}' exceeds declared DECIMAL({targetType.Precision},{targetType.Scale}) bounds."));
        }

        builder.Append(parsed);
    }

    private static bool FitsDecimalType(decimal value, Decimal128Type type)
    {
        if (decimal.Round(value, type.Scale, MidpointRounding.ToEven) != value)
        {
            return false;
        }

        var integerDigits = type.Precision - type.Scale;
        var maxIntegerExclusive = 1m;
        for (var i = 0; i < integerDigits; i++)
        {
            maxIntegerExclusive *= 10m;
        }

        return Math.Abs(decimal.Truncate(value)) < maxIntegerExclusive;
    }

    private static StringArray BuildNumericTextAttributeArray(
        ImmutableArray<Feature> features,
        string fieldName,
        ILogger? logger = null)
    {
        var builder = new StringArray.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(FormatNumericText(v)), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static string FormatNumericText(object value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        JsonElement { ValueKind: JsonValueKind.Number } element => element.GetRawText(),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private static decimal? ConvertToDecimal(object value) => value switch
    {
        decimal m => m,
        long l => l,
        ulong ul => ul,
        int i => i,
        uint u => u,
        short s => s,
        ushort us => us,
        sbyte sb => sb,
        byte b => b,
        string text => ParseDecimalText(text),
        JsonElement { ValueKind: JsonValueKind.String } element => ParseDecimalText(element.GetString()),
        JsonElement { ValueKind: JsonValueKind.Number } element => ParseDecimalText(element.GetRawText()),
        _ => null
    };

    private static decimal? ParseDecimalText(string? text)
        => decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static bool IsNonFiniteDecimalValue(object value) => value switch
    {
        double d => !double.IsFinite(d),
        float f => !float.IsFinite(f),
        string text => IsNonFiniteToken(text),
        JsonElement { ValueKind: JsonValueKind.String } element => IsNonFiniteToken(element.GetString()),
        _ => false
    };

    private static bool IsNonFiniteToken(string? text)
    {
        var trimmed = text?.Trim();
        return trimmed is not null && (
            trimmed.Equals("NaN", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Infinity", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("+Infinity", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("-Infinity", StringComparison.OrdinalIgnoreCase));
    }
}
