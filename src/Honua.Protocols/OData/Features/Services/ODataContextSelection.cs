// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;

namespace Honua.Protocols.OData.Services;

internal static class ODataContextSelection
{
    internal static string? BuildContextSelection(string? select, string? expand)
    {
        var accumulator = new SelectionAccumulator();
        if (!string.IsNullOrWhiteSpace(select))
        {
            accumulator.AddSelected(select);
        }

        if (!string.IsNullOrWhiteSpace(expand))
        {
            accumulator.AddExpanded(expand);
        }

        return accumulator.Build();
    }

    private sealed class SelectionAccumulator
    {
        private readonly List<string> _entries = [];
        private readonly Dictionary<string, int> _indexByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _expandedNames = new(StringComparer.OrdinalIgnoreCase);

        public void AddSelected(string select)
        {
            foreach (var item in select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!item.Equals("*", StringComparison.OrdinalIgnoreCase) && _indexByName.TryAdd(item, _entries.Count))
                {
                    _entries.Add(item);
                }
            }
        }

        public void AddExpanded(string expand)
        {
            foreach (var segment in SplitTopLevel(expand))
            {
                var expansion = segment.Trim();
                var optionIndex = expansion.IndexOf('(');
                var name = optionIndex < 0 ? expansion : expansion[..optionIndex].Trim();
                if (name.Length == 0 || !_expandedNames.Add(name))
                {
                    continue;
                }

                // Parentheses distinguish expanded navigation properties from selected
                // structural properties in an OData context URL.
                if (_indexByName.TryGetValue(name, out var existingIndex))
                {
                    _entries[existingIndex] = string.Empty;
                }

                _indexByName[name] = _entries.Count;
                _entries.Add($"{name}({BuildContextSelection(GetExpandedSelect(expansion, optionIndex), null)})");
            }
        }

        public string? Build()
        {
            var result = string.Join(",", _entries.Where(static entry => entry.Length > 0));
            return result.Length == 0 ? null : result;
        }
    }

    private static string? GetExpandedSelect(string expansion, int optionIndex)
    {
        if (optionIndex < 0 || !expansion.EndsWith(')'))
        {
            return null;
        }

        return expansion[(optionIndex + 1)..^1]
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(option => option.StartsWith("$select=", StringComparison.OrdinalIgnoreCase))?[8..];
    }

    internal static List<string> SplitTopLevel(string expression) =>
        ODataQueryTokenizer.SplitTopLevelRaw(expression, ',');

}
