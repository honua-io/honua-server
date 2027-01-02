// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Observability.Domain;

public sealed record OpsStoredEvent(OpsExternalEvent Event, DateTimeOffset ReceivedAt)
{
    public const int RetentionDays = 30;
}

public sealed record OpsStoredEventQuery
{
    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? To { get; init; }

    public string? Kind { get; init; }

    public OpsStoredEventCursor? After { get; init; }

    public required int PageSize { get; init; }
}

public sealed record OpsStoredEventPage(IReadOnlyList<OpsStoredEvent> Events, OpsStoredEventCursor? Next);

// The last event of a page. The next page starts at the event after it, newest first.
public sealed record OpsStoredEventCursor(DateTimeOffset OccurredAt, string EventId)
{
    private const char Separator = '.';

    public string Encode() => string.Create(CultureInfo.InvariantCulture, $"{OccurredAt.UtcTicks}{Separator}{EventId}");

    // Null when the value is not a cursor that Encode wrote.
    public static OpsStoredEventCursor? Decode(string value)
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
