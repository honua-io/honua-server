// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;

namespace Honua.Core.Features.FeatureStore.Domain;

public enum VersionDifferenceType
{
    Insert = 1,

    Update = 2,

    Delete = 3,
}

[Flags]
public enum VersionDifferenceTypes
{
    None = 0,

    Inserts = 1,

    Updates = 2,

    Deletes = 4,

    All = Inserts | Updates | Deletes,
}

public readonly record struct VersionDifferencesRequest
{
    public required Guid VersionId { get; init; }

    public long? FromMoment { get; init; }

    public IReadOnlyList<int>? LayerIds { get; init; }

    public VersionDifferenceTypes DifferenceTypes { get; init; } = VersionDifferenceTypes.All;

    public int Offset { get; init; }

    public int Limit { get; init; } = 1000;

    public VersionDifferencesRequest()
    {
    }
}

public readonly record struct VersionDifferenceFeature
{
    public required int LayerId { get; init; }

    public required long ObjectId { get; init; }

    public required VersionDifferenceType DifferenceType { get; init; }

    public string? GeometryWkt { get; init; }

    public string? AttributesJson { get; init; }

    public string? BaseGeometryWkt { get; init; }

    public string? BaseAttributesJson { get; init; }

    public required long BranchGeneration { get; init; }
}

public readonly record struct VersionDifferencesResult
{
    public required long FromMoment { get; init; }

    public required long ToMoment { get; init; }

    public required ImmutableArray<VersionDifferenceFeature> Differences { get; init; }

    public required bool ExceededTransferLimit { get; init; }

    public required int TotalCount { get; init; }
}

public readonly record struct VersionRowTarget(
    int LayerId,
    long ObjectId);

public readonly record struct VersionRestoreRowsRequest
{
    public required Guid VersionId { get; init; }

    public required IReadOnlyList<VersionRowTarget> Rows { get; init; }

    public long? Moment { get; init; }

    public string? CallerOwner { get; init; }

    public IReadOnlyDictionary<int, string>? PublicObjectIdFieldsByLayer { get; init; }
}

public readonly record struct VersionPostRowsRequest
{
    public required Guid VersionId { get; init; }

    public required IReadOnlyList<VersionRowTarget> Rows { get; init; }

    public IReadOnlyDictionary<int, string>? PublicObjectIdFieldsByLayer { get; init; }
}

public readonly record struct VersionRestoreRowOutcome
{
    public required int LayerId { get; init; }

    public required long ObjectId { get; init; }

    public required bool Restored { get; init; }

    public required string Reason { get; init; }
}

public readonly record struct VersionRestoreRowsResult(
    int RestoredCount,
    long BranchGeneration,
    ImmutableArray<VersionRestoreRowOutcome> Outcomes);
