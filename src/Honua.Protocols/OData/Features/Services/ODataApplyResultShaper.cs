// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Query;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal readonly record struct ODataResultPage(int? Skip, int? Top);

internal enum ODataResultCount
{
    Omitted,
    Included
}

internal sealed record ODataApplyResultOptions(string? OrderBy, ODataResultPage Page, ODataResultCount Count)
{
    public string? Filter { get; init; }
    public Func<IEnumerable<Dictionary<string, object?>>, string, IEnumerable<Dictionary<string, object?>>>? ApplyFilter { get; init; }
}

// Exact decimals arrive as text, so ordering needs to know which properties hold them.
internal sealed record ODataApplyResultSchema(ParsedAggregation Terminal, IReadOnlySet<string> DecimalFields);

// OData Data Aggregation evaluates $orderby, $skip, $top and $count on the result of $apply, so
// they shape the aggregated rows rather than the features read from the store.
internal static class ODataApplyResultShaper
{
    public static ODataAggregationResult Shape(
        ODataAggregationResult result,
        ODataApplyResultSchema schema,
        ODataApplyResultOptions? options)
    {
        if (options is null)
        {
            return result;
        }

        var rows = result.Value.Cast<Dictionary<string, object?>>().ToList();
        var decimalFields = ResultDecimalFields(schema);
        if (!string.IsNullOrWhiteSpace(options.Filter) && options.ApplyFilter is not null)
        {
            rows = FilterRows(rows, decimalFields, options);
        }

        var columns = new OrderingColumns(ResultProperties(schema.Terminal, rows), decimalFields);
        IEnumerable<Dictionary<string, object?>> shaped = Order(rows, columns, options.OrderBy);
        if (options.Page.Skip is > 0)
        {
            shaped = shaped.Skip(options.Page.Skip.Value);
        }

        if (options.Page.Top.HasValue)
        {
            shaped = shaped.Take(options.Page.Top.Value);
        }

        return new ODataAggregationResult
        {
            Context = result.Context,
            Count = options.Count == ODataResultCount.Included ? rows.Count : null,
            Value = shaped.Cast<object>().ToArray()
        };
    }

    // Filter and compute results take their properties from the rows, so an empty result has no names to check.
    private static HashSet<string>? ResultProperties(
        ParsedAggregation terminal,
        List<Dictionary<string, object?>> rows)
    {
        if (terminal.Type is AggregationType.Aggregate or AggregationType.GroupBy)
        {
            return (terminal.GroupByFields ?? [])
                .Concat((terminal.Aggregates ?? []).Select(aggregate => aggregate.Alias))
                .ToHashSet(StringComparer.Ordinal);
        }

        return rows.Count == 0 ? null : rows.SelectMany(row => row.Keys).ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<Dictionary<string, object?>> Order(
        List<Dictionary<string, object?>> rows,
        OrderingColumns columns,
        string? orderBy)
    {
        if (string.IsNullOrWhiteSpace(orderBy))
        {
            return rows;
        }

        return RequestedSort.Apply(rows, ParseOrderBy(orderBy, columns.Names).Select(ToSortTerm));

        SortTerm<Dictionary<string, object?>> ToSortTerm((string Property, bool Descending) item)
            => new(
                item.Property,
                columns.DecimalFields.Contains(item.Property)
                    ? row => DecimalOrderingValue(row.GetValueOrDefault(item.Property))
                    : row => row.GetValueOrDefault(item.Property),
                ResultValueComparer.Instance)
            { Descending = item.Descending };
    }

    private static IEnumerable<(string Property, bool Descending)> ParseOrderBy(
        string orderBy,
        HashSet<string>? properties)
    {
        foreach (var item in orderBy.Split(',', StringSplitOptions.TrimEntries))
        {
            var parts = item.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var descending = parts.Length == 2 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase);
            var ascending = parts.Length == 1 || parts.Length == 2 && parts[1].Equals("asc", StringComparison.OrdinalIgnoreCase);
            if (!descending && !ascending)
            {
                throw new ValidationException($"$orderby item '{item}' must be a property name followed by optional asc or desc.");
            }

            if (properties is null)
            {
                yield return IsPropertyName(parts[0])
                    ? (parts[0], descending)
                    : throw new ValidationException($"$orderby names '{parts[0]}', which is not a property name.");
                continue;
            }

            var property = properties.FirstOrDefault(name => name.Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                ?? throw new ValidationException(
                    $"$orderby names '{parts[0]}', which is not a property of the $apply result. Order by one of: {string.Join(", ", properties)}.");
            yield return (property, descending);
        }
    }

    private static bool IsPropertyName(string name)
        => (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_');

    private static object? DecimalOrderingValue(object? value)
        => value is string text && ODataDecimalText.Parse(text) is { } exact ? exact : value;

    private static IReadOnlySet<string> ResultDecimalFields(ODataApplyResultSchema schema)
    {
        if (schema.DecimalFields.Count == 0 || schema.Terminal.Aggregates is not { Length: > 0 } aggregates)
        {
            return schema.DecimalFields;
        }

        var fields = new HashSet<string>(schema.DecimalFields, StringComparer.OrdinalIgnoreCase);
        foreach (var aggregate in aggregates)
        {
            if (IsDecimalExtremum(aggregate, schema.DecimalFields))
            {
                fields.Add(aggregate.Alias);
            }
        }

        return fields;
    }

    private static bool IsDecimalExtremum(AggregateExpression aggregate, IReadOnlySet<string> decimalFields)
        => (aggregate.Function.Equals("min", StringComparison.OrdinalIgnoreCase)
            || aggregate.Function.Equals("max", StringComparison.OrdinalIgnoreCase))
           && !string.IsNullOrWhiteSpace(aggregate.Field)
           && decimalFields.Contains(aggregate.Field);

    private static List<Dictionary<string, object?>> FilterRows(
        List<Dictionary<string, object?>> rows,
        IReadOnlySet<string> decimalFields,
        ODataApplyResultOptions options)
    {
        if (decimalFields.Count == 0 || rows.Count == 0)
        {
            return options.ApplyFilter!(rows, options.Filter!).ToList();
        }

        var originalByView = new Dictionary<Dictionary<string, object?>, Dictionary<string, object?>>(
            rows.Count, ReferenceEqualityComparer.Instance);
        var views = new List<Dictionary<string, object?>>(rows.Count);
        foreach (var row in rows)
        {
            var view = CreateFilterView(row, decimalFields);
            originalByView[view] = row;
            views.Add(view);
        }

        return options.ApplyFilter!(views, options.Filter!)
            .Select(view => originalByView.TryGetValue(view, out var original) ? original : view)
            .ToList();
    }

    private static Dictionary<string, object?> CreateFilterView(
        Dictionary<string, object?> row,
        IReadOnlySet<string> decimalFields)
    {
        var view = new Dictionary<string, object?>(row.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in row)
        {
            view[key] = decimalFields.Contains(key) ? DecimalOrderingValue(value) : value;
        }

        return view;
    }

    private sealed record OrderingColumns(HashSet<string>? Names, IReadOnlySet<string> DecimalFields);

    internal sealed class ResultValueComparer : IComparer<object?>
    {
        public static readonly ResultValueComparer Instance = new();

        public int Compare(object? x, object? y)
        {
            if (x is null || y is null)
            {
                return (x is null ? 0 : 1) - (y is null ? 0 : 1);
            }

            if (CompareNumbers(x, y) is { } numeric)
            {
                return numeric;
            }

            if (x is string leftText && y is string rightText)
            {
                return string.CompareOrdinal(leftText, rightText);
            }

            if (x.GetType() == y.GetType() && x is IComparable comparable)
            {
                return comparable.CompareTo(y);
            }

            return string.CompareOrdinal(
                Convert.ToString(x, CultureInfo.InvariantCulture),
                Convert.ToString(y, CultureInfo.InvariantCulture));
        }

        private static int? CompareNumbers(object x, object y)
        {
            if (x is decimal leftExact && y is decimal rightExact)
            {
                return leftExact.CompareTo(rightExact);
            }

            if (x is ODataDecimalText leftDigits && y is ODataDecimalText rightDigits)
            {
                return leftDigits.CompareTo(rightDigits);
            }

            if (WholeNumber(x) is { } leftWhole && WholeNumber(y) is { } rightWhole)
            {
                return leftWhole.CompareTo(rightWhole);
            }

            return Number(x) is { } left && Number(y) is { } right ? left.CompareTo(right) : null;
        }

        private static long? WholeNumber(object value) => value switch
        {
            int or long or short => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out var whole) => whole,
            _ => null
        };

        private static double? Number(object value) => value switch
        {
            int or long or short or float or double or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            JsonElement { ValueKind: JsonValueKind.Number } element => element.GetDouble(),
            _ => null
        };
    }
}
