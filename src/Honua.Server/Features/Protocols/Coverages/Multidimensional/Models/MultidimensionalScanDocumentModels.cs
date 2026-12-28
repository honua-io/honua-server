// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional.Models;

internal sealed record MultidimensionalScanDocument
{
    public const string SchemaId = "honua.multidim-scan/v1";

    public string Schema { get; init; } = SchemaId;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CoverageId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LayerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ScannedAt { get; init; }

    public string Format { get; init; } = string.Empty;

    public int? Srid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MultidimensionalScanConventions? Conventions { get; init; }

    public MultidimensionalScanExtent? Extent { get; init; }

    public MultidimensionalScanResolution? Resolution { get; init; }

    public MultidimensionalScanTemporal? Temporal { get; init; }

    public MultidimensionalScanVertical? Vertical { get; init; }

    public bool? YAxisAscending { get; init; }

    public IReadOnlyList<MultidimensionalScanGroup> Groups { get; init; } = [];

    public IReadOnlyList<MultidimensionalScanVariable> Variables { get; init; } = [];

    public IReadOnlyList<MultidimensionalScanOmission> Omissions { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MultidimensionalCoverageDerivedLinks? DerivedLinks { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MultidimensionalScanProblem? DerivedZarrProblem { get; init; }
}

internal sealed record MultidimensionalScanConventions
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RawConventions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CfVersion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MultidimensionalScanCrsConvention? Crs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MultidimensionalScanTemporalConvention? Temporal { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MultidimensionalScanVerticalConvention? Vertical { get; init; }
}

internal sealed record MultidimensionalScanCrsConvention
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Srid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Authority { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GridMappingName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WktSummary { get; init; }
}

internal sealed record MultidimensionalScanTemporalConvention
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoordinateName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Units { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Calendar { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StandardName { get; init; }
}

internal sealed record MultidimensionalScanVerticalConvention
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoordinateName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Units { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Positive { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StandardName { get; init; }
}

internal sealed record MultidimensionalScanGroup
{
    public required string Path { get; init; }

    public required string Name { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentPath { get; init; }

    public IReadOnlyList<MultidimensionalScanDimension> Dimensions { get; init; } = [];

    public IReadOnlyList<string> Variables { get; init; } = [];

    public IReadOnlyList<string> ChildGroups { get; init; } = [];
}

internal sealed record MultidimensionalScanExtent
{
    public required double MinX { get; init; }
    public required double MinY { get; init; }
    public required double MaxX { get; init; }
    public required double MaxY { get; init; }
}

internal sealed record MultidimensionalScanResolution(double X, double Y);

internal sealed record MultidimensionalScanTemporal(DateTimeOffset Start, DateTimeOffset End, long StepCount);

internal sealed record MultidimensionalScanVertical
{
    public required double Min { get; init; }
    public required double Max { get; init; }
    public required long StepCount { get; init; }
    public required string Units { get; init; }
}

internal sealed record MultidimensionalScanVariable
{
    public string Name { get; init; } = string.Empty;

    public string GroupPath { get; init; } = "/";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FullName { get; init; }

    public string DataType { get; init; } = string.Empty;

    public IReadOnlyList<MultidimensionalScanDimension> Dimensions { get; init; } = [];

    public MultidimensionalScanChunkLayout? ChunkLayout { get; init; }

    public string? Units { get; init; }

    public string? LongName { get; init; }

    public string? StandardName { get; init; }

    public double? FillValue { get; init; }
}

internal sealed record MultidimensionalScanDimension(string Name, long Size, string Axis);

internal sealed record MultidimensionalScanChunkLayout
{
    public required IReadOnlyList<long> ChunkShape { get; init; }
    public required string Compression { get; init; }
    public required bool ShuffleFilter { get; init; }
}

internal sealed record MultidimensionalScanOmission(string Code, string Target, string Reason)
{
    public string Category { get; init; } = "metadata";
}

internal sealed record MultidimensionalScanProblem
{
    public required string Code { get; init; }

    public required string Title { get; init; }

    public required string Detail { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ZarrReasonCode { get; init; }
}

internal sealed record MultidimensionalCoverageDerivedLinks
{
    public long ZarrStoreId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ZarrVersion { get; init; }

    public string? ZarrFormat { get; init; }

    public string? PrimaryVariable { get; init; }

    public string ZarrTilesTemplate { get; init; } = string.Empty;

    public string ZarrPlanUrl { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OgcCoveragesUrl { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OgcCoveragesCollectionUrl { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WcsUrl { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageServerUrl { get; init; }
}
