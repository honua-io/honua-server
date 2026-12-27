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
        var brackets = new BracketReader();
        var position = 0;
        foreach (Match node in EpsgNodePattern().Matches(crsWkt))
        {
            for (; position < node.Index; position++)
            {
                brackets.Read(crsWkt[position]);
            }

            if (brackets is { Depth: 1, IsInQuote: false })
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

    // The positions of the member's keyword and of its closing bracket.
    // Scans once outside quoted strings so keywords inside a quoted name cannot trigger quadratic rescans.
    public static (int Start, int End)? FindMember(string wkt, string keyword)
    {
        var isInQuote = false;
        for (var i = 0; i <= wkt.Length - keyword.Length; i++)
        {
            var character = wkt[i];
            if (character == '"')
            {
                isInQuote = !isInQuote;
                continue;
            }

            if (isInQuote || !MatchesKeywordAt(wkt, i, keyword))
            {
                continue;
            }

            var open = SkipWhitespace(wkt, i + keyword.Length);
            if (open < wkt.Length && wkt[open] == '[' && FindMatchingBracket(wkt, open) is var end && end > open)
            {
                return (i, end);
            }
        }

        return null;
    }

    private static bool MatchesKeywordAt(string wkt, int index, string keyword)
    {
        if (index > 0 && (char.IsLetterOrDigit(wkt[index - 1]) || wkt[index - 1] == '_'))
        {
            return false;
        }

        return wkt.AsSpan(index, keyword.Length).Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static int SkipWhitespace(string wkt, int index)
    {
        while (index < wkt.Length && char.IsWhiteSpace(wkt[index]))
        {
            index++;
        }

        return index;
    }

    private static string? ExtractFirstMember(string wkt, string keyword)
        => FindMember(wkt, keyword) is { } member ? wkt[member.Start..(member.End + 1)] : null;

    private static int FindMatchingBracket(string wkt, int openIndex)
    {
        var brackets = new BracketReader();
        for (var i = openIndex; i < wkt.Length; i++)
        {
            brackets.Read(wkt[i]);
            if (brackets.Depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    [GeneratedRegex(@"\b(?:AUTHORITY|ID)\s*\[\s*""EPSG""\s*,\s*""?(?<code>\d{3,6})""?\s*[\],]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpsgNodePattern();

    // Counts open brackets; brackets inside a quoted name do not count.
    private sealed class BracketReader
    {
        public int Depth { get; private set; }

        public bool IsInQuote { get; private set; }

        public void Read(char character)
        {
            IsInQuote ^= character == '"';
            Depth += (character, IsInQuote) switch
            {
                ('[', false) => 1,
                (']', false) => -1,
                _ => 0,
            };
        }
    }
}
