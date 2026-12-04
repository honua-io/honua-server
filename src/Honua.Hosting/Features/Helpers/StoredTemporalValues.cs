// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Infrastructure.Helpers;

// A stored date or timestamp arrives as epoch milliseconds (GeoServices edits), numeric or ISO
// text (imports and seeds), a JSON element, or a CLR date type, depending on the write path.
internal static class StoredTemporalValues
{
    private const double MinEpochMilliseconds = -62_135_596_800_000;
    private const double MaxEpochMilliseconds = 253_402_300_799_999;

    public static DateTimeOffset? ToUtcInstant(object value) => value switch
    {
        DateTimeOffset instant => instant.ToUniversalTime(),
        DateTime timestamp => new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)),
        DateOnly day => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
        long epochMilliseconds => FromEpochMilliseconds(epochMilliseconds),
        int epochMilliseconds => FromEpochMilliseconds(epochMilliseconds),
        double epochMilliseconds => FromEpochMilliseconds(epochMilliseconds),
        string text => ParseText(text),
        JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var epochMilliseconds)
            => FromEpochMilliseconds(epochMilliseconds),
        JsonElement { ValueKind: JsonValueKind.String } element => ParseText(element.GetString() ?? string.Empty),
        _ => null
    };

    private static DateTimeOffset? FromEpochMilliseconds(double epochMilliseconds)
        => epochMilliseconds is >= MinEpochMilliseconds and <= MaxEpochMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)epochMilliseconds)
            : null;

    private static DateTimeOffset? ParseText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epochMilliseconds))
        {
            return FromEpochMilliseconds(epochMilliseconds);
        }

        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }
}
