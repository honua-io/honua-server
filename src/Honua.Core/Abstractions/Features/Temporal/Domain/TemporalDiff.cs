// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;

namespace Honua.Core.Features.Temporal.Domain;

public enum TemporalDiffChangeClass
{
    Added = 1,

    Removed = 2,

    AttributeChanged = 3,

    GeometryChanged = 4,

    // An update with no attribute or geometry difference between the window's images, or whose images the
    // change log did not keep (GeometryChanged is then null).
    Updated = 5
}

public sealed record TemporalFieldChange(
    string Field,
    object? OldValue,
    object? NewValue,
    bool Masked = false);

public sealed record TemporalFeatureDiff(
    long ObjectId,
    TemporalDiffChangeClass PrimaryClass,
    ImmutableArray<TemporalDiffChangeClass> Classes,
    bool? GeometryChanged,
    ImmutableArray<TemporalFieldChange> FieldChanges,
    TemporalAttribution? Attribution = null);

public sealed record TemporalDiffSummary
{
    public required int Added { get; init; }

    public required int Removed { get; init; }

    public required int AttributeChanged { get; init; }

    public required int GeometryChanged { get; init; }

    public required int Updated { get; init; }

    public required int Total { get; init; }
}

public sealed record TemporalDiffResult(
    string ServiceId,
    int LayerId,
    ResolvedTemporalCheckpoint FromCheckpoint,
    ResolvedTemporalCheckpoint ToCheckpoint,
    TemporalDiffSummary Summary,
    ImmutableArray<TemporalFeatureDiff> Changes,
    string? NextCursor);

public sealed record TemporalDiffRequest(
    TemporalCheckpoint From,
    TemporalCheckpoint? To = null,
    int? Limit = null,
    string? Cursor = null);
