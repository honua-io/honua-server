// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;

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

    public TimeOrderedCursor? After { get; init; }

    public required int PageSize { get; init; }
}

// Next names the last event of this page; the next page starts at the event after it, newest first.
public sealed record OpsStoredEventPage(IReadOnlyList<OpsStoredEvent> Events, TimeOrderedCursor? Next);
