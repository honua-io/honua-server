// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Import.Domain;

// Imports newest first: every import with a saved report, whoever ran it, and every import job that has no report.
public sealed record ImportListQuery
{
    public required ImportReportScope Scope { get; init; }

    // Names of ExecutionJobStatus. Empty means every status.
    public IReadOnlyList<string> Statuses { get; init; } = [];

    public ImportListCursor? After { get; init; }

    public int Limit { get; init; } = 50;
}

public sealed record ImportListEntry(string ImportId, string Status)
{
    public required DateTimeOffset StartedAt { get; init; }

    public ImportReport? Report { get; init; }
}

public sealed record ImportListPage(IReadOnlyList<ImportListEntry> Entries, ImportListCursor? Next);

// The last import of a page. The next page starts at the import before it.
public sealed record ImportListCursor(DateTimeOffset StartedAt, string ImportId)
{
    private const char Separator = '.';

    public string Encode() => string.Create(CultureInfo.InvariantCulture, $"{StartedAt.UtcTicks}{Separator}{ImportId}");

    public static bool TryDecode(string value, out ImportListCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(value);
        var separator = value.IndexOf(Separator, StringComparison.Ordinal);
        if (separator < 1 || separator == value.Length - 1
            || !long.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            cursor = new(default, string.Empty);
            return false;
        }

        cursor = new(new DateTimeOffset(ticks, TimeSpan.Zero), value[(separator + 1)..]);
        return true;
    }
}
