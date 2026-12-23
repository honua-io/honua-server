// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Honua.Core.Features.FileImport.Services;

// Finds the part of a WKT definition that describes the horizontal coordinates.
internal static partial class WktCrsScope
{
    private static readonly string[] HorizontalKeywords =
        ["PROJCRS", "PROJECTEDCRS", "PROJCS", "GEOGCRS", "GEOGRAPHICCRS", "GEODCRS", "GEOGCS"];

    // A compound definition carries a vertical system, a bound one carries a target system, and some files append a
    // vertical system after the horizontal one. The codes of those systems must not be taken for the data's own.
    public static string ToHorizontalCrs(string wkt)
    {
        if (StartsWithKeyword(wkt, "COMPD_CS") || StartsWithKeyword(wkt, "COMPOUNDCRS"))
        {
            return HorizontalKeywords.Select(keyword => ExtractFirstMember(wkt, keyword)).FirstOrDefault(member => member is not null) ?? wkt;
        }

        if (StartsWithKeyword(wkt, "BOUNDCRS"))
        {
            return ExtractFirstMember(wkt, "SOURCECRS") is { } source ? source[(source.IndexOf('[', StringComparison.Ordinal) + 1)..^1].Trim() : wkt;
        }

        var open = wkt.IndexOf('[', StringComparison.Ordinal);
        var close = open < 0 ? -1 : FindMatchingBracket(wkt, open);
        return close < 0 ? wkt : wkt[..(close + 1)];
    }

    // The EPSG code the system declares for itself, not one of a datum, unit or base system inside it.
    public static int? DeclaredEpsgCode(string crsWkt)
    {
        var depth = 0;
        var position = 0;
        var inQuote = false;
        foreach (Match node in EpsgNodePattern().Matches(crsWkt))
        {
            for (; position < node.Index; position++)
            {
                depth += BracketStep(crsWkt[position], ref inQuote);
            }

            if (depth == 1 && !inQuote)
            {
                return int.Parse(node.Groups["code"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    public static bool StartsWithKeyword(string wkt, string keyword)
        => wkt.AsSpan().TrimStart().StartsWith(keyword, StringComparison.OrdinalIgnoreCase);

    public static bool ContainsQuotedName(string wkt, string name)
        => wkt.Contains($"\"{name}\"", StringComparison.OrdinalIgnoreCase);

    public static bool TryFindMember(string wkt, string keyword, out int start, out int end)
    {
        for (start = wkt.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            start >= 0;
            start = wkt.IndexOf(keyword, start + keyword.Length, StringComparison.OrdinalIgnoreCase))
        {
            var open = start + keyword.Length;
            while (open < wkt.Length && char.IsWhiteSpace(wkt[open]))
            {
                open++;
            }

            end = open < wkt.Length && wkt[open] == '[' ? FindMatchingBracket(wkt, open) : -1;
            if (end > open)
            {
                return true;
            }
        }

        end = -1;
        return false;
    }

    private static string? ExtractFirstMember(string wkt, string keyword)
        => TryFindMember(wkt, keyword, out var start, out var end) ? wkt[start..(end + 1)] : null;

    private static int FindMatchingBracket(string wkt, int openIndex)
    {
        var depth = 0;
        var inQuote = false;
        for (var i = openIndex; i < wkt.Length; i++)
        {
            depth += BracketStep(wkt[i], ref inQuote);
            if (depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static int BracketStep(char character, ref bool inQuote)
    {
        inQuote ^= character == '"';
        return (character, inQuote) switch
        {
            ('[', false) => 1,
            (']', false) => -1,
            _ => 0,
        };
    }

    [GeneratedRegex(@"\b(?:AUTHORITY|ID)\s*\[\s*""EPSG""\s*,\s*""?(?<code>\d{3,6})""?\s*[\],]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpsgNodePattern();
}
