// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Ai.Grounding.Spec;

internal sealed partial class SpecGroundingService
{
    private const string NoFilterValueMessage = "The filter turn does not name a value to keep.";

    private static ClausePlanResult PlanExplicitFilter(
        string targetId,
        GroundingCatalogField[] stringFields,
        Match explicitFilter)
    {
        var fieldName = explicitFilter.Groups["field"].Value;
        var field = stringFields.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        if (field is null)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.InvalidMutation,
                $"Column '{fieldName}' is not a filterable text column on '{targetId}'.");
        }

        return PlanEqualsFilter(targetId, field, Unquote(explicitFilter.Groups["value"].Value.Trim()));
    }

    private static ClausePlanResult PlanEqualsFilter(string targetId, GroundingCatalogField field, string value)
    {
        if (value.Length == 0)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                NoFilterValueMessage);
        }

        var predicate = $"{field.Name} = '{value.Replace("'", "''", StringComparison.Ordinal)}'";
        return ClausePlanResult.FromMutation(new AddScopeClauseMutation(targetId, predicate));
    }

    // Drops words that name the filtered source, its layer or the column (singular or plural), keeping the value words.
    // When every word names one of those, the words are the value ("only private" on Public and Private Schools).
    // A quoted value is kept verbatim.
    private static FilterValue ExtractFilterValue(string candidate, IReadOnlySet<string> nonValueWords)
    {
        var trimmed = candidate.Trim();
        if (IsQuoted(trimmed))
        {
            return new QuotedFilterValue(Unquote(trimmed));
        }

        var valueText = WithoutWords(trimmed, nonValueWords);
        return new WordsFilterValue(Unquote(valueText.Length > 0 ? valueText : trimmed));
    }

    private static string WithoutWords(string text, IReadOnlySet<string> nonValueWords)
        => string.Join(
            ' ',
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(word => !nonValueWords.Contains(Singularize(word.ToLowerInvariant()))));

    private static bool IsQuoted(string text)
        => text.Length >= 2 && text[0] is '\'' or '"' && text[^1] == text[0];

    private static string Unquote(string text)
        => IsQuoted(text) ? text[1..^1] : text.Trim('\'', '"');

    [GeneratedRegex(@"^(?<field>[a-z_][a-z0-9_]*)\s*=\s*(?<value>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitFilterPattern();

    private abstract record FilterValue(string Text)
    {
        public abstract string WithoutWordsOf(string fieldName);
    }

    private sealed record QuotedFilterValue(string Text) : FilterValue(Text)
    {
        public override string WithoutWordsOf(string fieldName) => Text;
    }

    private sealed record WordsFilterValue(string Text) : FilterValue(Text)
    {
        public override string WithoutWordsOf(string fieldName)
            => ExtractFilterValue(Text, FoldWords(fieldName).ToHashSet(StringComparer.Ordinal)).Text;
    }
}
