// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Server.Features.Forms;

// Counts the lists of a submission while it is still text, so entries over a limit never become objects.
internal static class FormSubmissionEntryLimits
{
    // The largest number of attachments a deployment can allow on one feature.
    internal const int MaxAttachments = 100;

    // Three times the number of columns a table can have.
    internal const int MaxAnswers = 5_000;
    internal const int MaxRepeatRows = 10_000;

    private static readonly SubmissionList[] _lists =
    [
        new("values", MaxAnswers),
        new("attachments", MaxAttachments),
        new("repeatRowIds", MaxRepeatRows) { EntriesAreNested = true },
    ];

    private readonly record struct SubmissionList(string Name, int MaxEntries)
    {
        // The rows of repeatRowIds are listed below their section; the sections count as well.
        public bool EntriesAreNested { get; init; }
    }

    // Text that is not a submission is left for the deserializer, which reports it.
    public static string? FindError(ReadOnlySpan<byte> submission)
        => new ListScanner(submission).FindError();

    private ref struct ListScanner(ReadOnlySpan<byte> submission)
    {
        private Utf8JsonReader _reader = new(submission);

        public string? FindError()
        {
            if (!_reader.Read() || _reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            // A repeated property counts towards the same limit.
            var counts = new int[_lists.Length];
            while (_reader.Read() && _reader.TokenType == JsonTokenType.PropertyName)
            {
                var index = FindList();
                _reader.Read();
                if (index < 0)
                {
                    _reader.Skip();
                    continue;
                }

                var list = _lists[index];
                counts[index] += CountEntries(list, list.MaxEntries - counts[index]);
                if (counts[index] > list.MaxEntries)
                {
                    return $"'{list.Name}' has too many entries. Maximum per submission: {list.MaxEntries}.";
                }
            }

            return null;
        }

        private readonly int FindList()
        {
            for (var index = 0; index < _lists.Length; index++)
            {
                if (_reader.ValueTextEquals(_lists[index].Name))
                {
                    return index;
                }
            }

            return -1;
        }

        // Stops one entry after the remaining allowance.
        private int CountEntries(SubmissionList list, int remaining)
        {
            var count = 0;
            var listDepth = _reader.CurrentDepth;
            var isObject = _reader.TokenType == JsonTokenType.StartObject;
            if (!isObject && _reader.TokenType != JsonTokenType.StartArray)
            {
                return count;
            }

            while (count <= remaining && _reader.Read() && _reader.CurrentDepth > listDepth)
            {
                var isEntry = (_reader.CurrentDepth - listDepth) switch
                {
                    1 when isObject => _reader.TokenType == JsonTokenType.PropertyName,
                    1 => IsValue(_reader.TokenType),
                    2 => list.EntriesAreNested && IsValue(_reader.TokenType),
                    _ => false,
                };
                count += isEntry ? 1 : 0;
            }

            return count;
        }

        private static bool IsValue(JsonTokenType token)
            => token is not (JsonTokenType.EndObject or JsonTokenType.EndArray);
    }
}
