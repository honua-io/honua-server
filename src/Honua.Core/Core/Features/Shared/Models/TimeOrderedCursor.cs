// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Shared.Models;

// Names the last item of a page in a list that is ordered by time and then by id.
public sealed record TimeOrderedCursor(DateTimeOffset At, string Id)
{
    private const char Separator = '.';

    public string Encode() => string.Create(CultureInfo.InvariantCulture, $"{At.UtcTicks}{Separator}{Id}");

    // Null when the value is not a cursor that Encode wrote.
    public static TimeOrderedCursor? Decode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var separator = value.IndexOf(Separator, StringComparison.Ordinal);
        if (separator < 1 || separator == value.Length - 1
            || !long.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return null;
        }

        return new(new DateTimeOffset(ticks, TimeSpan.Zero), value[(separator + 1)..]);
    }
}
