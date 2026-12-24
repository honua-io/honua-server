// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Geoprocessing.Execution;

internal sealed class CsvRecordParser(string body, char delimiter)
{
    private readonly List<string> _fields = [];
    private readonly StringBuilder _current = new();
    private bool _inQuotes;
    private bool _fieldWasQuoted;
    private bool _recordHasField;
    // A byte order mark is not part of the first field, and would stop a quote there from opening it.
    private int _index = body.StartsWith('\uFEFF') ? 1 : 0;
    private int _line = 1;
    private int _quoteOpenedOnLine;

    public List<string>? ReadNext(CancellationToken cancellationToken)
    {
        while (_index < body.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var completed = _inQuotes ? StepQuoted() : StepUnquoted();
            if (completed is not null)
            {
                return completed;
            }
        }

        return _inQuotes ? throw UnbalancedQuote() : FlushPending();
    }

    // Reading on would fold the rows after the stray quote into one field and lose them.
    private TransformInputException UnbalancedQuote()
        => new(string.Create(
            CultureInfo.InvariantCulture,
            $"the quote opened on line {_quoteOpenedOnLine} is not balanced; close it, or double each quote inside a quoted field."));

    private char ReadCharacter()
    {
        var c = body[_index++];
        if (c == '\n' || (c == '\r' && (_index == body.Length || body[_index] != '\n')))
        {
            _line++;
        }

        return c;
    }

    private List<string>? StepQuoted()
    {
        var c = ReadCharacter();
        if (c != '"')
        {
            _current.Append(c);
            return null;
        }

        if (_index < body.Length && body[_index] == '"')
        {
            _current.Append('"');
            _index++;
        }
        else
        {
            _inQuotes = false;
        }

        return null;
    }

    private List<string>? StepUnquoted()
    {
        var c = ReadCharacter();
        if (c == '"' && !_fieldWasQuoted && IsBlank(_current))
        {
            _inQuotes = true;
            _fieldWasQuoted = true;
            _quoteOpenedOnLine = _line;
            _recordHasField = true;
            return null;
        }

        if (c == delimiter)
        {
            CompleteField();
            _recordHasField = true;
            return null;
        }

        if (c is not ('\r' or '\n'))
        {
            if (_fieldWasQuoted && _line > _quoteOpenedOnLine && !char.IsWhiteSpace(c))
            {
                throw UnbalancedQuote();
            }

            _current.Append(c);
            return null;
        }

        if (c == '\r' && _index < body.Length && body[_index] == '\n')
        {
            _ = ReadCharacter();
        }

        return FlushPending();
    }

    private static bool IsBlank(StringBuilder text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void CompleteField()
    {
        _fields.Add(_current.ToString());
        _current.Clear();
        _fieldWasQuoted = false;
    }

    private List<string>? FlushPending()
    {
        if (!_recordHasField && _current.Length == 0)
        {
            return null;
        }

        CompleteField();
        var result = _fields.Count > 1 || !string.IsNullOrWhiteSpace(_fields[0])
            ? new List<string>(_fields)
            : null;
        _fields.Clear();
        _recordHasField = false;
        return result;
    }
}
