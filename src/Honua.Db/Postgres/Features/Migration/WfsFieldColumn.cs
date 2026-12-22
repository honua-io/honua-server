// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Xml;
using Honua.Core.Features.Migration.Domain;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Migration;

// The column that stores one WFS property. The column type, the parameter type and the value conversion are chosen
// together: a prepared statement does not check that a parameter's .NET type matches its column.
internal sealed class WfsFieldColumn
{
    private static readonly WfsFieldColumn Text = new("TEXT", NpgsqlDbType.Text, ToText);
    private static readonly WfsFieldColumn Bigint = new("BIGINT", NpgsqlDbType.Bigint, element => ToInteger<long>(element));
    private static readonly WfsFieldColumn Integer = new("INTEGER", NpgsqlDbType.Integer, element => ToInteger<int>(element));
    private static readonly WfsFieldColumn DoublePrecision = new("DOUBLE PRECISION", NpgsqlDbType.Double, element => ToDouble(element));
    private static readonly WfsFieldColumn Boolean = new("BOOLEAN", NpgsqlDbType.Boolean, element => ToBoolean(element));
    private static readonly WfsFieldColumn Timestamp = new("TIMESTAMPTZ", NpgsqlDbType.TimestampTz, element => ToUtcTimestamp(element));
    private static readonly WfsFieldColumn Date = new("DATE", NpgsqlDbType.Date, element => ToDate(element));
    private static readonly WfsFieldColumn Time = new("TIME", NpgsqlDbType.Time, element => ToTime(element));

    // PostgreSQL parses the source digits itself, because xsd:decimal has no precision limit and .NET decimal does.
    private static readonly WfsFieldColumn Numeric = new("NUMERIC", NpgsqlDbType.Text, ToText) { IsCastFromText = true };

    private static readonly Dictionary<string, WfsFieldColumn> ByXsdType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["long"] = Bigint,
        ["int"] = Bigint,
        ["integer"] = Bigint,
        ["nonNegativeInteger"] = Bigint,
        ["positiveInteger"] = Bigint,
        ["nonPositiveInteger"] = Bigint,
        ["negativeInteger"] = Bigint,
        ["unsignedInt"] = Bigint,
        ["unsignedLong"] = Bigint,
        ["short"] = Integer,
        ["unsignedShort"] = Integer,
        ["byte"] = Integer,
        ["unsignedByte"] = Integer,
        ["decimal"] = Numeric,
        ["double"] = DoublePrecision,
        ["float"] = DoublePrecision,
        ["boolean"] = Boolean,
        ["dateTime"] = Timestamp,
        ["dateTimeStamp"] = Timestamp,
        ["date"] = Date,
        ["time"] = Time,
    };

    private readonly Func<JsonElement, object> _convert;

    private WfsFieldColumn(string sqlType, NpgsqlDbType parameterType, Func<JsonElement, object> convert)
    {
        SqlType = sqlType;
        ParameterType = parameterType;
        _convert = convert;
    }

    public string SqlType { get; }

    public NpgsqlDbType ParameterType { get; }

    private bool IsCastFromText { get; init; }

    public static WfsFieldColumn For(MigrationInventoryField field)
    {
        var type = field.FieldType ?? string.Empty;
        return ByXsdType.GetValueOrDefault(type[(type.LastIndexOf(':') + 1)..], Text);
    }

    public string ParameterExpression(string parameterName)
        => IsCastFromText ? $"CAST(@{parameterName} AS {SqlType})" : $"@{parameterName}";

    public object ToParameterValue(JsonElement element)
        => element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? DBNull.Value : _convert(element);

    private static string ToText(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();

    private static T ToInteger<T>(JsonElement element)
        where T : struct, IBinaryInteger<T>, IMinMaxValue<T>
        => decimal.TryParse(ToText(element), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && decimal.IsInteger(number)
            && number >= decimal.CreateChecked(T.MinValue)
            && number <= decimal.CreateChecked(T.MaxValue)
                ? T.CreateChecked(number)
                : throw Mismatch("a whole number in range");

    private static double ToDouble(JsonElement element) => ToText(element) switch
    {
        "INF" or "+INF" => double.PositiveInfinity,
        "-INF" => double.NegativeInfinity,
        var text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && !double.IsInfinity(number) => number,
        _ => throw Mismatch("a number"),
    };

    private static bool ToBoolean(JsonElement element) => ToText(element) switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => throw Mismatch("a boolean"),
    };

    private static DateTimeOffset ToUtcTimestamp(JsonElement element)
        => element.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(element.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
                ? instant
                : throw Mismatch("a date and time");

    private static DateOnly ToDate(JsonElement element)
    {
        var (date, time) = ToLocalDateAndTime(element, "a calendar date");
        return time == TimeOnly.MinValue ? date : throw Mismatch("a calendar date");
    }

    private static TimeOnly ToTime(JsonElement element) => ToLocalDateAndTime(element, "a time of day").Time;

    // The source's own calendar date and clock time, without shifting either to another time zone.
    private static (DateOnly Date, TimeOnly Time) ToLocalDateAndTime(JsonElement element, string expected)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw Mismatch(expected);
        }

        try
        {
            var value = XmlConvert.ToDateTimeOffset(element.GetString()!).DateTime;
            return (DateOnly.FromDateTime(value), TimeOnly.FromDateTime(value));
        }
        catch (FormatException)
        {
            throw Mismatch(expected);
        }
    }

    private static FormatException Mismatch(string expected) => new($"A property value is not {expected}.");
}
