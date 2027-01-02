// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Import.Domain;

// Imports newest first: every import with a saved report, whoever ran it, and every import job that has no report.
public sealed record ImportListQuery
{
    public required ImportReportScope Scope { get; init; }

    // Names of ExecutionJobStatus. Empty means every status.
    public IReadOnlyList<string> Statuses { get; init; } = [];

    public TimeOrderedCursor? After { get; init; }

    public int Limit { get; init; } = 50;
}

public sealed record ImportListEntry(string ImportId, string Status)
{
    public required DateTimeOffset StartedAt { get; init; }

    public ImportReport? Report { get; init; }
}

// Next names the last import of this page; the next page starts at the import before it.
public sealed record ImportListPage(IReadOnlyList<ImportListEntry> Entries, TimeOrderedCursor? Next);
