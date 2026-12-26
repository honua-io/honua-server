// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.FeatureStore.Domain;

public static partial class FeatureVersionToken
{
    private const int ExactDecimalDigits = 28;
    private const int MaxDecimalTextLength = 4096;
    private const int StackCharLimit = 128;

    private enum DecimalSign
    {
        Positive,
        Negative
    }

    private enum MantissaKind
    {
        Invalid,
        Zero,
        NonZero
    }

    private readonly record struct DecimalParts(DecimalSign Sign, string SignificantDigits, long ScientificExponent);

    private readonly record struct SignificantRange(int FirstNonZero, int LastNonZero);

    private readonly record struct MantissaScan(MantissaKind Kind, int IntDigits, SignificantRange Range);

    private static string? CanonicalizeDecimal(object? value)
    {
        var text = value switch
        {
            string stored => stored,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement { ValueKind: JsonValueKind.Number } element => element.GetRawText(),
            sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal
                => Convert.ToString(value, CultureInfo.InvariantCulture),
            _ => null
        };
        return text is not null && text.Length <= MaxDecimalTextLength
            ? CanonicalizeDecimalSpan(text.AsSpan().Trim())
            : null;
    }

    private static string? CanonicalizeDecimalSpan(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return null;
        }

        var sign = span[0] == '-' ? DecimalSign.Negative : DecimalSign.Positive;
        var rest = span[0] is '+' or '-' ? span[1..] : span;
        var exponentAt = rest.IndexOfAny('e', 'E');
        var mantissa = exponentAt < 0 ? rest : rest[..exponentAt];
        var (exponentValid, explicitExponent) = exponentAt < 0 ? (true, 0L) : ParseExponent(rest[(exponentAt + 1)..]);
        if (!exponentValid)
        {
            return null;
        }

        var scan = ScanMantissa(mantissa);
        if (scan.Kind == MantissaKind.Invalid)
        {
            return null;
        }

        if (scan.Kind == MantissaKind.Zero)
        {
            return "0";
        }

        if (explicitExponent is not { } exponent
            || AddExponent(scan.IntDigits - 1L - scan.Range.FirstNonZero, exponent) is not { } scientificExponent)
        {
            return null;
        }

        return FormatCanonicalDecimal(new DecimalParts(sign, ExtractSignificantDigits(mantissa, scan.Range), scientificExponent));
    }

    private static (bool Valid, long? Value) ParseExponent(ReadOnlySpan<char> exponentSpan)
    {
        if (exponentSpan.IsEmpty)
        {
            return (false, null);
        }

        var start = exponentSpan[0] is '+' or '-' ? 1 : 0;
        if (start == exponentSpan.Length)
        {
            return (false, null);
        }

        foreach (var ch in exponentSpan[start..])
        {
            if (!char.IsAsciiDigit(ch))
            {
                return (false, null);
            }
        }

        return long.TryParse(
            exponentSpan,
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? (true, parsed)
            : (true, null);
    }

    private static MantissaScan ScanMantissa(ReadOnlySpan<char> mantissa)
    {
        var hasDot = false;
        var digits = 0;
        var intDigits = 0;
        var firstNonZero = -1;
        var lastNonZero = -1;
        foreach (var ch in mantissa)
        {
            if (ch == '.' && !hasDot)
            {
                hasDot = true;
                intDigits = digits;
                continue;
            }

            if (!char.IsAsciiDigit(ch))
            {
                return default;
            }

            if (ch != '0')
            {
                firstNonZero = firstNonZero < 0 ? digits : firstNonZero;
                lastNonZero = digits;
            }

            digits++;
        }

        return digits == 0
            ? default
            : new MantissaScan(
                firstNonZero < 0 ? MantissaKind.Zero : MantissaKind.NonZero,
                hasDot ? intDigits : digits,
                new SignificantRange(firstNonZero, lastNonZero));
    }

    private static long? AddExponent(long offset, long exponent)
        => (exponent > 0 && offset > long.MaxValue - exponent)
            || (exponent < 0 && offset < long.MinValue - exponent)
                ? null
                : offset + exponent;

    private static string ExtractSignificantDigits(ReadOnlySpan<char> mantissa, SignificantRange range)
    {
        var length = range.LastNonZero - range.FirstNonZero + 1;
        var buffer = length <= StackCharLimit ? stackalloc char[length] : new char[length];
        var digitIndex = 0;
        var written = 0;
        foreach (var ch in mantissa)
        {
            if (ch == '.')
            {
                continue;
            }

            if (digitIndex >= range.FirstNonZero && digitIndex <= range.LastNonZero)
            {
                buffer[written++] = ch;
            }

            digitIndex++;
        }

        return new string(buffer[..written]);
    }

    private static string FormatCanonicalDecimal(DecimalParts parts)
    {
        if (parts.SignificantDigits.Length <= ExactDecimalDigits
            && parts.ScientificExponent is >= -ExactDecimalDigits and <= ExactDecimalDigits)
        {
            var fractionalDigits = Math.Max(0, parts.SignificantDigits.Length - 1 - (int)parts.ScientificExponent);
            if (fractionalDigits <= ExactDecimalDigits
                && decimal.TryParse(
                    FormatPlainDecimal(parts),
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out var exactDecimal))
            {
                return exactDecimal.ToString("G29", CultureInfo.InvariantCulture);
            }
        }

        return FormatScientificDecimal(parts);
    }

    private static string FormatPlainDecimal(DecimalParts parts)
    {
        var digits = parts.SignificantDigits;
        var exponent = (int)parts.ScientificExponent;
        Span<char> buffer = stackalloc char[64];
        var written = 0;
        if (parts.Sign == DecimalSign.Negative)
        {
            buffer[written++] = '-';
        }

        if (exponent < 0)
        {
            buffer[written++] = '0';
            buffer[written++] = '.';
            var leadingZeros = -exponent - 1;
            buffer.Slice(written, leadingZeros).Fill('0');
            written += leadingZeros;
            digits.AsSpan().CopyTo(buffer[written..]);
            return new string(buffer[..(written + digits.Length)]);
        }

        var integerCount = exponent + 1;
        if (integerCount >= digits.Length)
        {
            digits.AsSpan().CopyTo(buffer[written..]);
            written += digits.Length;
            var trailingZeros = integerCount - digits.Length;
            buffer.Slice(written, trailingZeros).Fill('0');
            return new string(buffer[..(written + trailingZeros)]);
        }

        digits.AsSpan(0, integerCount).CopyTo(buffer[written..]);
        written += integerCount;
        buffer[written++] = '.';
        digits.AsSpan(integerCount).CopyTo(buffer[written..]);
        return new string(buffer[..(written + digits.Length - integerCount)]);
    }

    private static string FormatScientificDecimal(DecimalParts parts)
    {
        var digits = parts.SignificantDigits;
        var exponentText = parts.ScientificExponent.ToString(CultureInfo.InvariantCulture);
        var length = (parts.Sign == DecimalSign.Negative ? 1 : 0) + digits.Length + (digits.Length > 1 ? 1 : 0) + 1 + exponentText.Length;
        var buffer = length <= StackCharLimit ? stackalloc char[length] : new char[length];
        var written = 0;
        if (parts.Sign == DecimalSign.Negative)
        {
            buffer[written++] = '-';
        }

        buffer[written++] = digits[0];
        if (digits.Length > 1)
        {
            buffer[written++] = '.';
            digits.AsSpan(1).CopyTo(buffer[written..]);
            written += digits.Length - 1;
        }

        buffer[written++] = 'e';
        exponentText.AsSpan().CopyTo(buffer[written..]);
        return new string(buffer[..(written + exponentText.Length)]);
    }
}
