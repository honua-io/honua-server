// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Queries.Filters;

public static class ODataQueryTokenizer
{
    public static List<string> SplitTopLevel(string? value, char separator = ',')
    {
        var raw = SplitTopLevelRaw(value, separator);
        var trimmed = new List<string>(raw.Count);
        foreach (var part in raw)
        {
            var segment = part.Trim();
            if (segment.Length > 0)
            {
                trimmed.Add(segment);
            }
        }

        return trimmed;
    }

    public static List<string> SplitTopLevelRaw(string? value, char separator = ',')
    {
        var parts = new List<string>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return parts;
        }

        var state = new ScanState();
        for (var i = 0; i < value.Length; i++)
        {
            if (state.TryAdvanceQuote(value, ref i))
            {
                continue;
            }

            if (state.TrySplit(value, i, separator) is { } segment)
            {
                parts.Add(segment);
                continue;
            }

            state.UpdateDepth(value[i]);
        }

        if (state.Start < value.Length)
        {
            parts.Add(value[state.Start..]);
        }

        return parts;
    }

    private struct ScanState
    {
        public int Depth;
        public bool InQuotes;
        public int Start;

        public bool TryAdvanceQuote(string value, ref int index)
        {
            if (value[index] != '\'')
            {
                return false;
            }

            if (InQuotes && index + 1 < value.Length && value[index + 1] == '\'')
            {
                index++;
                return true;
            }

            InQuotes = !InQuotes;
            return true;
        }

        public string? TrySplit(string value, int index, char separator)
        {
            if (InQuotes || Depth != 0 || value[index] != separator)
            {
                return null;
            }

            var segment = value[Start..index];
            Start = index + 1;
            return segment;
        }

        public void UpdateDepth(char current)
        {
            if (InQuotes)
            {
                return;
            }

            if (current == '(')
            {
                Depth++;
            }
            else if (current == ')')
            {
                Depth = Math.Max(0, Depth - 1);
            }
        }
    }
}
