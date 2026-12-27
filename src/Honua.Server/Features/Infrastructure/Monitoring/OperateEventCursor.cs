// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Opaque cursor for newest-first event timeline pagination. Tracks the boundary timestamp
// and the event IDs already returned at that exact timestamp so ties are never skipped.
internal sealed class OperateEventCursor
{
    private const char TimestampSeparator = '|';
    private const char IdSeparator = '\n';

    public required DateTimeOffset Timestamp { get; init; }

    public required IReadOnlySet<string> SeenEventIds { get; init; }

    public bool ShouldInclude(OperateEvent item)
    {
        if (item.OccurredAt < Timestamp)
        {
            return true;
        }

        if (item.OccurredAt > Timestamp)
        {
            return false;
        }

        return !SeenEventIds.Contains(item.EventId);
    }

    public static string? BuildNext(IReadOnlyList<OperateEvent> pageItems, OperateEventCursor? previous)
    {
        if (pageItems.Count == 0)
        {
            return null;
        }

        var boundary = pageItems[^1].OccurredAt;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (previous is not null && previous.Timestamp == boundary)
        {
            seen.UnionWith(previous.SeenEventIds);
        }

        foreach (var item in pageItems)
        {
            if (item.OccurredAt == boundary)
            {
                seen.Add(item.EventId);
            }
        }

        var payload = string.Concat(
            boundary.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
            TimestampSeparator.ToString(),
            string.Join(IdSeparator, seen.OrderBy(static id => id, StringComparer.Ordinal)));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static bool IsValid(string? raw)
        => string.IsNullOrEmpty(raw) || DecodeOrNull(raw) is not null;

    public static OperateEventCursor? DecodeOrNull(string? raw)
    {
        var text = DecodePayload(raw);
        if (text is null)
        {
            return null;
        }

        var separator = text.IndexOf(TimestampSeparator, StringComparison.Ordinal);
        if (separator <= 0
            || !long.TryParse(text.AsSpan(0, separator), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            || ticks < DateTimeOffset.MinValue.Ticks
            || ticks > DateTimeOffset.MaxValue.Ticks)
        {
            return null;
        }

        var idsPart = text[(separator + 1)..];
        var ids = idsPart.Length == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(idsPart.Split(IdSeparator, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        return new OperateEventCursor
        {
            Timestamp = new DateTimeOffset(ticks, TimeSpan.Zero),
            SeenEventIds = ids,
        };
    }

    private static string? DecodePayload(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var base64 = raw.Replace('-', '+').Replace('_', '/');
        var padded = base64.Length % 4 == 0
            ? base64
            : base64.PadRight(base64.Length + (4 - (base64.Length % 4)), '=');
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static (OperateEventFilter SourceFilter, OperateEventCursor? Cursor) ParseSourceFilter(OperateEventFilter filter)
    {
        if (string.IsNullOrEmpty(filter.Cursor))
        {
            return (filter, null);
        }

        var cursor = DecodeOrNull(filter.Cursor)
            ?? throw new ArgumentException("Invalid timeline cursor.", nameof(filter));
        var paddedUpper = cursor.Timestamp > DateTimeOffset.MaxValue.AddSeconds(-1)
            ? DateTimeOffset.MaxValue
            : cursor.Timestamp.AddSeconds(1);
        var upper = filter.To is { } existing && existing < paddedUpper ? existing : paddedUpper;
        return (filter with { To = upper }, cursor);
    }

    public static OperateEventPage FinalizePage(OperateEventPageDraft draft)
    {
        draft.Collected.Sort(static (left, right) =>
        {
            var cmp = right.OccurredAt.CompareTo(left.OccurredAt);
            return cmp != 0 ? cmp : string.Compare(right.EventId, left.EventId, StringComparison.Ordinal);
        });
        var trimmed = draft.Collected.Take(draft.PageSize).ToArray();
        var truncated = draft.SourceTruncated || draft.Collected.Count > draft.PageSize;
        return new OperateEventPage
        {
            Items = trimmed,
            PartialResult = draft.Partial,
            Truncated = truncated,
            NextCursor = truncated ? BuildNext(trimmed, draft.Cursor) : null,
            SourceErrors = draft.SourceErrors,
        };
    }
}

internal sealed class OperateEventPageDraft
{
    public required List<OperateEvent> Collected { get; init; }

    public required OperateEventFilter Filter { get; init; }

    public OperateEventCursor? Cursor { get; init; }

    public required int PageSize { get; init; }

    public required bool Partial { get; init; }

    public required bool SourceTruncated { get; init; }

    public Dictionary<OperateEventKind, string>? SourceErrors { get; init; }
}

internal sealed class OperateEventReadRequest
{
    public required OperateEventFilter Filter { get; init; }

    public OperateEventCursor? Cursor { get; init; }

    public required int PageSize { get; init; }
}
