// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal readonly record struct ODataResultPage(int? Skip, int? Top);

internal sealed record ODataApplyResultOptions(string? OrderBy, ODataResultPage Page, bool IncludeCount);

// Exact decimals arrive as canonical text, so ordering needs to know which properties hold them.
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
        var columns = new OrderingColumns(ResultProperties(schema.Terminal, rows), schema.DecimalFields);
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
            Count = options.IncludeCount ? rows.Count : null,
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

        var items = ParseOrderBy(orderBy, columns.Names).ToList();

        IOrderedEnumerable<Dictionary<string, object?>>? ordered = null;
        foreach (var (property, descending) in items)
        {
            var isDecimal = columns.DecimalFields.Contains(property);
            Func<Dictionary<string, object?>, object?> key = row => OrderingValue(row.GetValueOrDefault(property), isDecimal);
            ordered = (ordered, descending) switch
            {
                (null, false) => rows.OrderBy(key, ResultValueComparer.Instance),
                (null, true) => rows.OrderByDescending(key, ResultValueComparer.Instance),
                (_, false) => ordered.ThenBy(key, ResultValueComparer.Instance),
                (_, true) => ordered.ThenByDescending(key, ResultValueComparer.Instance),
            };
        }

        return ordered ?? (IEnumerable<Dictionary<string, object?>>)rows;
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

    // A value beyond System.Decimal's range still orders as a number, through double.
    private static object? OrderingValue(object? value, bool isDecimal)
    {
        if (!isDecimal || value is not string text)
        {
            return value;
        }

        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact))
        {
            return exact;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var approximate) ? approximate : value;
    }

    private sealed record OrderingColumns(HashSet<string>? Names, IReadOnlySet<string> DecimalFields);

    private sealed class ResultValueComparer : IComparer<object?>
    {
        public static readonly ResultValueComparer Instance = new();

        public int Compare(object? x, object? y)
        {
            if (x is null || y is null)
            {
                return (x is null ? 0 : 1) - (y is null ? 0 : 1);
            }

            if (x is decimal leftExact && y is decimal rightExact)
            {
                return leftExact.CompareTo(rightExact);
            }

            if (TryGetWholeNumber(x, out var leftWhole) && TryGetWholeNumber(y, out var rightWhole))
            {
                return leftWhole.CompareTo(rightWhole);
            }

            if (TryGetNumber(x, out var left) && TryGetNumber(y, out var right))
            {
                return left.CompareTo(right);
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

        private static bool TryGetWholeNumber(object value, out long number)
        {
            switch (value)
            {
                case int or long or short:
                    number = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    return true;
                case JsonElement { ValueKind: JsonValueKind.Number } element:
                    return element.TryGetInt64(out number);
                default:
                    number = 0;
                    return false;
            }
        }

        private static bool TryGetNumber(object value, out double number)
        {
            switch (value)
            {
                case int or long or short or float or double or decimal:
                    number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    return true;
                case JsonElement { ValueKind: JsonValueKind.Number } element:
                    number = element.GetDouble();
                    return true;
                default:
                    number = 0;
                    return false;
            }
        }
    }
}
