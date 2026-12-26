// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Honua.Ai.Grounding;

internal static partial class GroundingTokenizer
{
    private static readonly FrozenSet<string> Stopwords =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "a", "an", "the", "and", "or", "but", "if", "of", "to", "in",
            "on", "at", "by", "for", "with", "from", "into", "over", "under",
            "as", "that", "this", "these", "those", "is", "are", "was", "were",
            "be", "been", "being", "it", "its", "my", "our", "your", "their",
            "do", "does", "did", "has", "have", "had", "i", "we", "you", "they",
            "me", "us", "he", "she", "them", "so", "than", "then", "such", "via",
            "per", "up", "down", "out", "about", "any", "all", "each", "some",
            "no", "not", "only", "own", "same", "very", "can", "will", "just",
            "let", "lets", "me", "please",
        }.ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"[a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var lowered = text.ToLowerInvariant();
        var matches = TokenPattern().Matches(lowered);
        if (matches.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(matches.Count);

        foreach (var raw in matches.Select(match => match.Value))
        {
            if (raw.Length == 1)
            {
                // Single letters rarely carry meaning; drop them so noise
                // words like "a"/"i"/"s" do not leak past the stopword list.
                continue;
            }

            if (Stopwords.Contains(raw))
            {
                continue;
            }

            var stem = Stem(raw);
            if (seen.Add(stem))
            {
                result.Add(stem);
            }
        }

        return result;
    }

    public static FrozenSet<string> TokenizeToSet(string? text)
    {
        var tokens = Tokenize(text);
        return tokens.Count == 0
            ? FrozenSet<string>.Empty
            : tokens.ToFrozenSet(StringComparer.Ordinal);
    }

    private static readonly FrozenSet<string> ShortWordsEndingInS =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "axis", "bias", "does", "goes", "lens", "mars", "news", "plus", "this", "thus",
        }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> PreservedIngNouns =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "building", "ceiling", "crossing", "housing", "landing", "parking", "spring", "zoning",
        }.ToFrozenSet(StringComparer.Ordinal);

    private static string Stem(string token)
    {
        // Narrow suffix rules for common geospatial plurals and verbs
        // ("maps" -> "map", "buffering" -> "buffer") while keeping nouns
        // like "building" distinct from the verb "build".
        if (token.Length <= 3)
        {
            return token;
        }

        if (token.Length == 4)
        {
            return token.EndsWith('s')
                && !token.EndsWith("ss", StringComparison.Ordinal)
                && !ShortWordsEndingInS.Contains(token)
                    ? token[..^1]
                    : token;
        }

        if (token.EndsWith("ies", StringComparison.Ordinal))
        {
            return token[..^3] + "y";
        }

        if (token.EndsWith("ing", StringComparison.Ordinal))
        {
            return PreservedIngNouns.Contains(token) ? token : token[..^3];
        }

        if (token.EndsWith("ed", StringComparison.Ordinal))
        {
            return token[..^2];
        }

        if (token.EndsWith("es", StringComparison.Ordinal))
        {
            return token[..^2];
        }

        if (token.EndsWith('s'))
        {
            return token[..^1];
        }

        return token;
    }
}
