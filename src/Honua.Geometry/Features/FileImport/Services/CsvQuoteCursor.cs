// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services;

internal readonly struct CsvQuoteCursor
{
    private static readonly CsvQuoteCursor FieldStart = new() { AtFieldStart = true };
    private static readonly CsvQuoteCursor InsideQuotes = new() { InQuotes = true };
    private static CsvQuoteCursor MidField => default;

    public bool InQuotes { get; private init; }

    public bool AtFieldStart { get; private init; }

    public static CsvQuoteCursor Start => FieldStart;

    public CsvQuoteCursor Advance(ReadOnlySpan<char> text, char delimiter)
    {
        var state = this;
        for (var i = 0; i < text.Length; i++)
        {
            if (state.InQuotes)
            {
                var step = AdvanceInsideQuotes(text, i);
                i = step.Index;
                state = step.Cursor;
                continue;
            }

            state = state.AdvanceOutsideQuotes(text[i], delimiter);
        }

        return state;
    }

    private static (CsvQuoteCursor Cursor, int Index) AdvanceInsideQuotes(ReadOnlySpan<char> text, int index)
    {
        if (text[index] != '"')
        {
            return (InsideQuotes, index);
        }

        if (index + 1 < text.Length && text[index + 1] == '"')
        {
            return (InsideQuotes, index + 1);
        }

        return (MidField, index);
    }

    private CsvQuoteCursor AdvanceOutsideQuotes(char ch, char delimiter)
    {
        if (ch == delimiter)
        {
            return FieldStart;
        }

        return ch == '"' && AtFieldStart ? InsideQuotes : MidField;
    }
}
