// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services;

// Walks the fields of one CSV record without copying them.
internal ref struct CsvFieldScanner(ReadOnlySpan<char> record, char delimiter)
{
    private readonly ReadOnlySpan<char> _record = record;
    private int _fieldStart;
    private int _closingQuote;
    private int _fieldEnd = -1;

    // A quote opens a field only when it is the first character of that field.
    // A stray inch-mark in 12" is literal text, not a multi-line quoted field.
    public bool IsQuoted { get; private set; }

    public static int CountFields(ReadOnlySpan<char> record, char delimiter)
    {
        var scanner = new CsvFieldScanner(record, delimiter);
        var fields = 0;
        while (scanner.MoveNext())
        {
            fields++;
        }

        return fields;
    }

    public bool MoveNext()
    {
        _fieldStart = _fieldEnd + 1;
        if (_fieldStart > _record.Length)
        {
            return false;
        }

        IsQuoted = _fieldStart < _record.Length && _record[_fieldStart] == '"';
        _closingQuote = IsQuoted ? FindClosingQuote(_fieldStart + 1) : _fieldStart;
        var searchStart = IsQuoted ? Math.Min(_closingQuote + 1, _record.Length) : _fieldStart;
        var delimiterOffset = _record[searchStart..].IndexOf(delimiter);
        _fieldEnd = delimiterOffset < 0 ? _record.Length : searchStart + delimiterOffset;
        return true;
    }

    // Text after the closing quote is kept as written.
    public readonly string ReadText()
    {
        if (!IsQuoted)
        {
            return _record[_fieldStart.._fieldEnd].ToString();
        }

        var quoted = _record[(_fieldStart + 1).._closingQuote].ToString().Replace("\"\"", "\"", StringComparison.Ordinal);
        return _closingQuote < _fieldEnd ? string.Concat(quoted, _record[(_closingQuote + 1).._fieldEnd]) : quoted;
    }

    // The index past the record when the quote is never closed.
    private readonly int FindClosingQuote(int start)
    {
        while (true)
        {
            var offset = _record[start..].IndexOf('"');
            if (offset < 0)
            {
                return _record.Length;
            }

            var quote = start + offset;
            if (quote + 1 >= _record.Length || _record[quote + 1] != '"')
            {
                return quote;
            }

            start = quote + 2;
        }
    }
}
