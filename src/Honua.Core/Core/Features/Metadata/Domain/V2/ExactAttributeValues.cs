// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Honua.Core.Features.Metadata.Domain.V2;

public static partial class ExactAttributeValues
{
    private const string DateFormat = "yyyy'-'MM'-'dd";

    // Without trailing fractional zeros.
    private const string CanonicalTimeFormat = "HH':'mm':'ss.FFFFFFF";

    private static readonly string[] TimeFormats =
    [
        "HH':'mm':'ss",
        "HH':'mm':'ss'.'f", "HH':'mm':'ss'.'ff", "HH':'mm':'ss'.'fff", "HH':'mm':'ss'.'ffff",
        "HH':'mm':'ss'.'fffff", "HH':'mm':'ss'.'ffffff", "HH':'mm':'ss'.'fffffff",
    ];

    private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"^[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimePattern();

    [GeneratedRegex(
        @"^(?<local>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?)(?<zone>Z|(?<sign>[+-])(?<hours>[0-9]{2}):(?<minutes>[0-9]{2}))\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex TimestampOffsetPattern();

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalPattern();

    public static DateOnly ParseDate(string value)
    {
        if (!DatePattern().IsMatch(value)
            || !DateOnly.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new ArgumentException($"date_value '{value}' is not a calendar date in YYYY-MM-DD form.");
        }

        return date;
    }

    public static TimeOnly ParseTime(string value)
    {
        // TimeOnly parsing accepts 24:00:00; the wire range ends at 23:59:59.9999999.
        if (!TimePattern().IsMatch(value)
            || value.StartsWith("24", StringComparison.Ordinal)
            || !TimeOnly.TryParseExact(value, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            throw new ArgumentException($"time_value '{value}' is not a local time in HH:mm:ss[.fffffff] form.");
        }

        return time;
    }

    public static string FormatTime(TimeOnly time) => time.ToString(CanonicalTimeFormat, CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestampOffset(string value)
    {
        var match = TimestampOffsetPattern().Match(value);
        if (!match.Success)
        {
            throw new ArgumentException($"timestamp_offset_value '{value}' is not an RFC 3339 timestamp with an offset.");
        }

        var offset = TimeSpan.Zero;
        if (match.Groups["sign"].Success)
        {
            var hours = int.Parse(match.Groups["hours"].Value, CultureInfo.InvariantCulture);
            var minutes = int.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture);
            offset = new TimeSpan(hours, minutes, 0);
            if (minutes > 59 || offset > MaxOffset)
            {
                throw new ArgumentException($"timestamp_offset_value '{value}' has an offset outside ±14:00.");
            }

            if (match.Groups["sign"].Value == "-")
            {
                offset = offset.Negate();
            }
        }

        var local = match.Groups["local"].Value;
        var date = ParseDate(local[..10]);
        var time = ParseTime(local[11..]);
        try
        {
            return new DateTimeOffset(date.ToDateTime(time, DateTimeKind.Unspecified), offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ExactValueRangeException($"timestamp_offset_value '{value}' is outside the representable range.");
        }
    }

    public static decimal ParseDecimal(string value)
    {
        if (!DecimalPattern().IsMatch(value))
        {
            throw new ArgumentException($"decimal_value '{value}' is not an exact base-10 number.");
        }

        // Lexically valid but outside the decimal range: the server cannot hold it.
        if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number))
        {
            throw new ExactValueRangeException($"decimal_value '{value}' is outside the supported decimal range.");
        }

        var exact = number.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(exact, value, StringComparison.Ordinal)
            && !string.Equals(exact, NormalizeNegativeZero(value), StringComparison.Ordinal))
        {
            throw new ExactValueRangeException($"decimal_value '{value}' exceeds the supported decimal precision.");
        }

        return number;
    }

    // A canonical base-10 number (optional sign, no exponent, no leading zeros) is also a valid
    // JSON number of any length.
    public static bool IsCanonicalDecimalText(string? value)
        => value is not null && DecimalPattern().IsMatch(value);

    // A stored attribute value (exact decimal text, CLR number, JSON number or string) as a finite
    // double for formats without an exact decimal type. Text parses culture-invariantly.
    public static double? ToFiniteDouble(object? value)
    {
        var number = value switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            long l => l,
            int i => i,
            short s => s,
            string text => ParseInvariantDouble(text),
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var parsed) => parsed,
            JsonElement { ValueKind: JsonValueKind.String } element => ParseInvariantDouble(element.GetString()),
            _ => double.NaN
        };
        return double.IsFinite(number) ? number : null;
    }

    // Canonical exact text for a client-supplied number, keeping a JSON number's own digits; null
    // when the value is not a finite number. Used by adapters whose wire format has no exact type.
    public static string? FormatDecimalNumber(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Number } element => CanonicalDecimalText(element.GetRawText()),
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        double d when double.IsFinite(d) => CanonicalDecimalText(d.ToString("R", CultureInfo.InvariantCulture)),
        float f when float.IsFinite(f) => CanonicalDecimalText(((double)f).ToString("R", CultureInfo.InvariantCulture)),
        _ => null
    };

    // RFC 3339 UTC text for an integral epoch-millisecond number; null for anything else.
    public static string? FormatEpochMilliseconds(object? value) => value switch
    {
        long l => FormatUtcInstant(l),
        int i => FormatUtcInstant(i),
        double d when IsWholeEpochMilliseconds(d) => FormatUtcInstant((long)d),
        JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out var epoch) => FormatUtcInstant(epoch),
        _ => null
    };

    private const double MaxEpochMilliseconds = 253_402_300_800_000d;

    // Whole milliseconds only. The zero check is on the integer bits of the residual so a new
    // floating-point equality is not introduced.
    private static bool IsWholeEpochMilliseconds(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= MaxEpochMilliseconds)
        {
            return false;
        }

        var residual = value - Math.Truncate(value);
        return BitConverter.DoubleToInt64Bits(residual + 0d) == 0L;
    }

    private static string? CanonicalDecimalText(string text)
    {
        if (IsCanonicalDecimalText(text))
        {
            return text;
        }

        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        // decimal.TryParse flushes an underflow to zero and rounds a long significand.
        // An exponent form that does not reconstruct is not an exact value.
        if ((text.Contains('e') || text.Contains('E')) && !ExponentTextFitsDecimal(text, number))
        {
            return null;
        }

        return number.ToString(CultureInfo.InvariantCulture);
    }

    private static bool ExponentTextFitsDecimal(string text, decimal parsed)
    {
        var span = text.AsSpan().Trim();
        var marker = span.LastIndexOfAny('e', 'E');
        if (marker <= 0 || marker == span.Length - 1)
        {
            return false;
        }

        var mantissaText = span[..marker];
        if (SignificantDigits(mantissaText) > 28)
        {
            return false;
        }

        if (!int.TryParse(span[(marker + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exponent)
            || !decimal.TryParse(mantissaText, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mantissa))
        {
            return false;
        }

        try
        {
            if (exponent >= 0)
            {
                return mantissa * Pow10(exponent) == parsed;
            }

            var divisor = Pow10(-exponent);
            var scaled = mantissa / divisor;
            return scaled == parsed && scaled * divisor == mantissa;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static int SignificantDigits(ReadOnlySpan<char> mantissa)
    {
        var digits = 0;
        var seen = false;
        foreach (var character in mantissa)
        {
            if (character is '+' or '-' or '.')
            {
                continue;
            }

            if (!char.IsDigit(character))
            {
                return int.MaxValue;
            }

            if (character == '0' && !seen)
            {
                continue;
            }

            seen = true;
            digits++;
        }

        return digits;
    }

    private static decimal Pow10(int exponent)
    {
        var value = 1m;
        for (var i = 0; i < exponent; i++)
        {
            value = checked(value * 10m);
        }

        return value;
    }

    private static string? FormatUtcInstant(long epochMilliseconds)
        => ToUtcInstant(epochMilliseconds)?
            .ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'", CultureInfo.InvariantCulture);

    public static DateTime? ToUtcInstant(long epochMilliseconds)
        => FromUnixTimeMillisecondsOrNull(epochMilliseconds)?.UtcDateTime;

    // UTC DateTimeOffset for a bounded epoch-millisecond integer; null when out of range.
    public static DateTimeOffset? FromUnixTimeMillisecondsOrNull(long milliseconds)
        => milliseconds is >= MinEpochMilliseconds and <= MaxUtcEpochMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : null;

    // UTC DateTimeOffset for a finite, bounded epoch-millisecond double; null otherwise.
    public static DateTimeOffset? FromUnixTimeMillisecondsOrNull(double milliseconds)
        => double.IsFinite(milliseconds)
            && milliseconds is >= MinEpochMilliseconds and <= MaxUtcEpochMilliseconds
            ? FromUnixTimeMillisecondsOrNull(Convert.ToInt64(milliseconds, CultureInfo.InvariantCulture))
            : null;

    public const long MinEpochMilliseconds = -62_135_596_800_000;
    public const long MaxUtcEpochMilliseconds = 253_402_300_799_999;

    private static double ParseInvariantDouble(string? text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : double.NaN;

    private static string NormalizeNegativeZero(string value)
        => value.StartsWith('-') && value.AsSpan(1).TrimStart('0').TrimStart('.').TrimStart('0').IsEmpty
            ? value[1..]
            : value;
}

public sealed class ExactValueRangeException(string message) : Exception(message);
