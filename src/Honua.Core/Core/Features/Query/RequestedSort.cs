// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Query;

public sealed record SortTerm<TRow>(string Name, Func<TRow, object?> Key, IComparer<object?> Values)
{
    public bool Descending { get; init; }
}

public static class RequestedSort
{
    public const int MaxTerms = 100;

    // Empty entries do not count, because the parsers skip them.
    public static bool ExceedsMaxTerms(string? commaSeparatedTerms)
    {
        var text = commaSeparatedTerms.AsSpan();
        var terms = 0;
        foreach (var entry in text.Split(','))
        {
            if (!text[entry].IsWhiteSpace() && ++terms > MaxTerms)
            {
                return true;
            }
        }

        return false;
    }

    public static string TooManyTermsMessage(string parameterName)
        => $"{parameterName} accepts at most {MaxTerms} sort terms.";

    // Rows that tie on every term keep their order.
    public static IReadOnlyList<TRow> Apply<TRow>(IEnumerable<TRow> rows, IEnumerable<SortTerm<TRow>> terms)
    {
        var distinctTerms = terms.DistinctBy(static term => term.Name, StringComparer.Ordinal).ToArray();
        return rows
            .Select(row => (Row: row, Keys: Array.ConvertAll(distinctTerms, term => term.Key(row))))
            .OrderBy(static keyed => keyed.Keys, new SortKeysComparer<TRow>(distinctTerms))
            .Select(static keyed => keyed.Row)
            .ToArray();
    }

    public static IReadOnlyList<TRow> OrderUntilCancelled<TRow>(
        IEnumerable<TRow> rows, Comparison<TRow> comparison, CancellationToken cancellationToken)
    {
        var comparer = Comparer<TRow>.Create((left, right) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return comparison(left, right);
        });
        try
        {
            return [.. rows.Order(comparer)];
        }
        catch (InvalidOperationException) when (cancellationToken.IsCancellationRequested)
        {
            // The runtime's sort wraps what a comparer throws.
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class SortKeysComparer<TRow>(SortTerm<TRow>[] terms) : IComparer<object?[]>
    {
        public int Compare(object?[]? left, object?[]? right)
        {
            for (var i = 0; i < terms.Length; i++)
            {
                var order = terms[i].Descending
                    ? terms[i].Values.Compare(right![i], left![i])
                    : terms[i].Values.Compare(left![i], right![i]);
                if (order != 0)
                {
                    return order;
                }
            }

            return 0;
        }
    }
}
