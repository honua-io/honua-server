// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

// Unsafe names, reserved import columns, system columns, nested values, and keys past the column cap stay in the properties document.
internal sealed partial class ImportTypedColumnInference(bool preserveStringScalars = false, bool inferTemporalStrings = true)
{
    internal const int MaxColumns = 255;

    // Integers beyond 2^53 and decimals with more than 15 significant digits do not survive a double.
    private const long MaxExactDoubleInteger = 1L << 53;
    private const int MaxExactDoubleDigits = 15;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "geometry",
        "properties",
        "created_at",
        "xmin",
        "xmax",
        "cmin",
        "cmax",
        "ctid",
        "tableoid"
    };

    private readonly Dictionary<string, Kind> _columns = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _exactNames = new(StringComparer.Ordinal);

    public void Observe(string name, object? value, int sourceRow = 0)
        => ObserveKind(name, ClassifyObserved(name, value, sourceRow));

    public void ObserveText(string name)
    {
        KeepAsText(name);
        ObserveKind(name, Kind.Text);
    }

    private void ObserveKind(string name, Kind observed)
    {
        if (!IsPromotableName(name))
        {
            NoteUnpromotableName(name);
            return;
        }

        var exists = _columns.TryGetValue(name, out var current);
        if (!exists && _columns.Count >= MaxColumns)
        {
            NoteOverflowName(name);
            return;
        }

        if (exists && !_exactNames.Contains(name))
        {
            _columns[name] = Kind.Reject;
            NoteCaseCollision(name);
            return;
        }

        _exactNames.Add(name);

        _columns[name] = current == Kind.None ? observed : Merge(current, observed);
    }

    public IReadOnlyList<ImportTypedColumn> Resolve()
    {
        var columns = new List<ImportTypedColumn>(_columns.Count);
        foreach (var (name, kind) in _columns)
        {
            if (PostgresType(DecidedKind(name, kind)) is { } postgresType)
            {
                columns.Add(new ImportTypedColumn { Name = name, PostgresType = postgresType });
            }
        }

        return columns;
    }

    internal static bool IsReservedName(string name) => ReservedNames.Contains(name);

    private static bool IsPromotableName(string name)
        => IsSafeIdentifier(name) && !ReservedNames.Contains(name);

    private static bool IsSafeIdentifier(string name)
        => name.Length is > 0 and <= 63 && IdentifierPattern().IsMatch(name);

    private static Kind Classify(object? value, bool preserveStringScalars, bool inferTemporalStrings) => value switch
    {
        null or DBNull => Kind.Null,
        string text => ClassifyString(text, preserveStringScalars, inferTemporalStrings),
        bool => Kind.Boolean,
        JsonElement element => ClassifyJsonElement(element, preserveStringScalars, inferTemporalStrings),
        byte or sbyte or short or ushort or int or uint => Kind.Bigint,
        long integer => ClassifyInteger(integer),
        ulong unsigned => ClassifyUnsigned(unsigned),
        float or double => Kind.Double,
        decimal number => ClassifyDecimal(number),
        DateOnly => Kind.Date,
        DateTime or DateTimeOffset => Kind.Timestamp,
        Guid => Kind.Text,
        byte[] or TimeOnly => Kind.Reject,
        IDictionary or IEnumerable => Kind.Reject,
        _ => Kind.Reject
    };

    private static Kind ClassifyUnsigned(ulong value)
    {
        if (value <= long.MaxValue)
        {
            return ClassifyInteger((long)value);
        }

        var widened = (double)value;
        return (ulong)widened == value ? Kind.Double : Kind.Reject;
    }

    private static Kind ClassifyDecimal(decimal value)
    {
        if (value == decimal.Truncate(value) && value >= long.MinValue && value <= long.MaxValue)
        {
            return ClassifyInteger((long)value);
        }

        return Kind.Double;
    }

    private static Kind ClassifyJsonElement(JsonElement element, bool preserveStringScalars, bool inferTemporalStrings) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => Kind.Null,
        JsonValueKind.True or JsonValueKind.False => Kind.Boolean,
        JsonValueKind.String => ClassifyString(element.GetString() ?? string.Empty, preserveStringScalars, inferTemporalStrings),
        JsonValueKind.Number when element.TryGetInt64(out var integer) => ClassifyInteger(integer),
        JsonValueKind.Number when element.TryGetDouble(out var number) && double.IsFinite(number) => Kind.Double,
        _ => Kind.Reject
    };

    private static Kind ClassifyString(string value, bool preserveStringScalars, bool inferTemporalStrings)
    {
        // Preserve explicit strings, such as identifiers with leading zeroes. GeoJSON
        // has no native date scalar, so its caller can also request temporal inference.
        if (preserveStringScalars)
        {
            if (inferTemporalStrings && DatePattern().IsMatch(value)
                && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                return Kind.Date;
            }

            if (inferTemporalStrings && TimestampPrefixPattern().IsMatch(value)
                && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
            {
                return Kind.Timestamp;
            }

            return Kind.Text;
        }

        if (value.Length == 0)
        {
            return Kind.Null;
        }

        if (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return Kind.Boolean;
        }

        if (FloatPattern().IsMatch(value))
        {
            return ClassifyNumberText(value);
        }

        if (DatePattern().IsMatch(value)
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return Kind.Date;
        }

        if (TimestampPrefixPattern().IsMatch(value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            return Kind.Timestamp;
        }

        return Kind.Text;
    }

    private static Kind ClassifyInteger(long value)
        => value is >= -MaxExactDoubleInteger and <= MaxExactDoubleInteger ? Kind.Bigint : Kind.WideBigint;

    // Codes such as ZIP, FIPS and parcel numbers look numeric but are identifiers: a leading zero, or a
    // value no numeric type holds exactly, keeps the column text so the stored value matches the file.
    private static Kind ClassifyNumberText(string value)
    {
        var unsigned = value.StartsWith('-') ? value[1..] : value;
        if (unsigned.Length > 1 && unsigned[0] == '0' && unsigned[1] != '.')
        {
            return Kind.Text;
        }

        if (IntegerPattern().IsMatch(value))
        {
            return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
                ? ClassifyInteger(integer)
                : Kind.Text;
        }

        var significantDigits = SignificantDigitCount(unsigned);
        return significantDigits <= MaxExactDoubleDigits
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)
            && (number != 0 || significantDigits == 0)
                ? Kind.Double
                : Kind.Text;
    }

    private static int SignificantDigitCount(string unsignedNumber)
    {
        var exponentIndex = unsignedNumber.IndexOfAny(['e', 'E']);
        var mantissa = exponentIndex >= 0 ? unsignedNumber[..exponentIndex] : unsignedNumber;
        return mantissa.Replace(".", string.Empty, StringComparison.Ordinal).Trim('0').Length;
    }

    private static Kind Merge(Kind current, Kind next)
    {
        if (current is Kind.Reject || next is Kind.Reject)
        {
            return Kind.Reject;
        }

        if (current is Kind.None or Kind.Null)
        {
            return next;
        }

        if (next is Kind.Null)
        {
            return current;
        }

        if (current == next)
        {
            return current;
        }

        return MergeNumbers(current, next);
    }

    private static Kind MergeNumbers(Kind current, Kind next)
    {
        if ((current is Kind.Bigint && next is Kind.Double) || (current is Kind.Double && next is Kind.Bigint))
        {
            return Kind.Double;
        }

        if ((current is Kind.Bigint && next is Kind.WideBigint) || (current is Kind.WideBigint && next is Kind.Bigint))
        {
            return Kind.WideBigint;
        }

        return Kind.Text;
    }

    private static string? PostgresType(Kind kind) => kind switch
    {
        Kind.Null or Kind.Text => "text",
        Kind.Bigint or Kind.WideBigint => "bigint",
        Kind.Double => "double precision",
        Kind.Boolean => "boolean",
        Kind.Date => "date",
        Kind.Timestamp => "timestamp with time zone",
        _ => null
    };

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"^-?[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^-?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex FloatPattern();

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampPrefixPattern();

    private enum Kind
    {
        None = 0,
        Null,
        Bigint,
        WideBigint,
        Double,
        Boolean,
        Text,
        Date,
        Timestamp,
        Reject
    }
}
