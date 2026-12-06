// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.FileImport.Services;

// A date-time written without a UTC offset, such as 2024-03-15 08:30:00, is stored as that clock time in UTC.
// When the source meant local time, every value shifts, so the import names each such column.
internal sealed partial class ImportTypedColumnInference
{
    private readonly Dictionary<string, string> _zonelessTimestamps = new(StringComparer.OrdinalIgnoreCase);

    private void NoteZonelessTimestamp(string name, object? value)
    {
        var text = value switch
        {
            string scalar => scalar,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };

        if (text is null || _zonelessTimestamps.ContainsKey(name) || _zonelessTimestamps.Count >= MaxColumns
            || !TimestampPrefixPattern().IsMatch(text)
            || !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            || parsed.Kind != DateTimeKind.Unspecified)
        {
            return;
        }

        _zonelessTimestamps[name] = text;
    }

    private string? ZonelessTimestampWarning(string column)
        => _zonelessTimestamps.TryGetValue(column, out var example)
            ? string.Create(CultureInfo.InvariantCulture,
                $"Column '{column}' holds date-times without a time zone, such as {QuoteValue(example)}; they were read as UTC. "
                + "If they are local times, add the UTC offset (for example 2024-03-15T08:30:00-10:00) and re-import.")
            : null;
}
