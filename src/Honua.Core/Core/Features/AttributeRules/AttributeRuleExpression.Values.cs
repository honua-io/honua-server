// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.AttributeRules;

public static partial class AttributeRuleExpression
{
    private static readonly string[] IsoTemporalFormats =
    [
        "yyyy'-'MM'-'dd",
        "yyyy'-'MM'-'dd'T'HH':'mm':'ssK",
        "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'FFFFFFFK"
    ];

    internal static object? UnwrapJsonScalar(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        _ => value
    };

    private static DateTimeOffset? TryParseTemporalInstant(object? value) => value switch
    {
        DateTimeOffset offset => offset.ToUniversalTime(),
        DateTime dt => new DateTimeOffset(
            dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc),
            TimeSpan.Zero),
        DateOnly d => new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, TimeSpan.Zero),
        string text => TryParseIsoTemporalText(text),
        JsonElement { ValueKind: JsonValueKind.String } el => TryParseIsoTemporalText(el.GetString()),
        _ => null
    };

    private static DateTimeOffset? TryParseIsoTemporalText(string? text)
        => text is not null && DateTimeOffset.TryParseExact(
                text, IsoTemporalFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    internal static decimal? TryParseDecimal(object? value) => value switch
    {
        decimal m => m,
        long l => l,
        int i => i,
        short s => s,
        byte b => b,
        string str when decimal.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        JsonElement { ValueKind: JsonValueKind.Number } el when el.TryGetDecimal(out var parsed) => parsed,
        JsonElement { ValueKind: JsonValueKind.String } el
            when decimal.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    internal static bool TryToDouble(object? value, out double result)
    {
        var parsed = value switch
        {
            ExactRuleNumber exact => exact.ToDouble(),
            double d => d,
            float f => f,
            decimal m => (double)m,
            long l => l,
            int i => i,
            short s => s,
            byte b => b,
            JsonElement el => ParseJsonDouble(el),
            string str when double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => (double?)null
        };
        result = parsed.GetValueOrDefault();
        return parsed.HasValue;
    }

    private static double? ParseJsonDouble(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetDouble(out var parsed) => parsed,
        JsonValueKind.String
            when double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };
}
