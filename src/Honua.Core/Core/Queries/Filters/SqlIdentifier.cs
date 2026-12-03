// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Core.Queries.Filters;

public static class SqlIdentifier
{
    // PostgreSQL truncates identifiers beyond NAMEDATALEN - 1 bytes, which would let two
    // distinct column names collapse onto one.
    private const int MaxIdentifierUtf8Bytes = 63;

    public static string QuoteIdentifier(string identifier)
        => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    // A column-style name: a letter of any script or underscore, then letters, combining
    // marks, decimal digits or underscores, within PostgreSQL's 63-byte limit. Quotes,
    // whitespace, punctuation and control characters are rejected, so a passing name is
    // safe to emit through QuoteIdentifier. Columns such as 名前 or länge_straße are
    // legitimate PostgreSQL identifiers.
    public static bool IsUnicodeIdentifier(string? identifier)
        => HasUnicodeIdentifierShape(identifier)
            && Encoding.UTF8.GetByteCount(identifier!) <= MaxIdentifierUtf8Bytes;

    // Any name PostgreSQL stores as a column: QuoteIdentifier escapes embedded quotes, so only
    // control characters (NUL cannot be sent at all) and truncation are refused.
    public static bool IsQuotableIdentifier(string? identifier)
        => !string.IsNullOrEmpty(identifier)
            && !identifier.Any(char.IsControl)
            && Encoding.UTF8.GetByteCount(identifier) <= MaxIdentifierUtf8Bytes;

    // Maps a column name such as "Zip Code", "2020_pop" or "pop-density" onto the identifier
    // shape protocols can express: every other character becomes '_', and a name that cannot
    // start an identifier gains a leading '_'.
    public static string ToUnicodeIdentifier(string name)
    {
        var builder = new StringBuilder(name.Length + 1);
        foreach (var rune in name.EnumerateRunes())
        {
            if (builder.Length == 0 && !IsIdentifierStart(rune))
            {
                builder.Append('_');
            }

            if (IsIdentifierPart(rune))
            {
                builder.Append(rune.ToString());
            }
            else
            {
                builder.Append('_');
            }
        }

        return builder.Length == 0 ? "_" : builder.ToString();
    }

    // The character rules of IsUnicodeIdentifier without the byte limit, for names that
    // are bound as JSON keys rather than emitted as identifiers.
    public static bool HasUnicodeIdentifierShape(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return false;
        }

        var first = true;
        foreach (var rune in identifier.EnumerateRunes())
        {
            var allowed = first ? IsIdentifierStart(rune) : IsIdentifierPart(rune);
            if (!allowed)
            {
                return false;
            }

            first = false;
        }

        return true;
    }

    public static bool IsIdentifierStart(Rune rune)
        => rune.Value == '_' || Rune.IsLetter(rune);

    public static bool IsIdentifierPart(Rune rune)
        => IsIdentifierStart(rune)
            || Rune.IsDigit(rune)
            || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
}
