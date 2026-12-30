// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

public static class ImportRowCategories
{
    public const string InvalidGeometry = "invalid-geometry";

    public const string RepairedGeometry = "repaired-geometry";

    public const string AntimeridianSplit = "antimeridian-split";

    public const string GeometryTooLarge = "geometry-too-large";

    public const string CoordinateOutOfRange = "coordinate-out-of-range";

    public const string TypeMismatch = "type-mismatch";

    public const string MissingRequired = "missing-required";

    public const string DuplicateKey = "duplicate-key";

    public const string UnreadableRow = "unreadable-row";

    public const string WriteFailed = "write-failed";
}

public static class ImportRowActions
{
    public const string Rejected = "rejected";

    public const string Repaired = "repaired";
}

// One source row the import rejected or changed. Rejected rows carry the source attributes and
// geometry as supplied, so the person who owns the data can download, correct and re-import them.
public sealed record ImportRowIssue
{
    public int? SourceRow { get; init; }

    public string? FeatureId { get; init; }

    public required string Category { get; init; }

    public required string Action { get; init; }

    public required string Reason { get; init; }

    public string? Field { get; init; }

    public string? SourcePropertiesJson { get; init; }

    public string? SourceGeometryWkt { get; init; }

    // A rejected row whose source data could not be kept, so its download is incomplete.
    public bool SourceOmitted { get; init; }

    public bool IsRejected => Action == ImportRowActions.Rejected;
}
