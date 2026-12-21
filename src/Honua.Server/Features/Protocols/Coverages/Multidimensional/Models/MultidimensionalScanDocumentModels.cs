// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional.Models;

internal sealed record MultidimensionalScanDocument
{
    public const string SchemaId = "honua.multidim-scan/v1";

    public string Schema { get; init; } = SchemaId;

    public string Format { get; init; } = string.Empty;

    public int? Srid { get; init; }

    public MultidimensionalScanExtent? Extent { get; init; }

    public MultidimensionalScanResolution? Resolution { get; init; }

    public MultidimensionalScanTemporal? Temporal { get; init; }

    public MultidimensionalScanVertical? Vertical { get; init; }

    public bool? YAxisAscending { get; init; }

    public IReadOnlyList<MultidimensionalScanVariable> Variables { get; init; } = [];

    public IReadOnlyList<MultidimensionalScanOmission> Omissions { get; init; } = [];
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

internal sealed record MultidimensionalScanOmission(string Code, string Target, string Reason);

internal sealed record MultidimensionalCoverageDerivedLinks
{
    public long ZarrStoreId { get; init; }

    public string? ZarrFormat { get; init; }

    public string? PrimaryVariable { get; init; }

    public string ZarrTilesTemplate { get; init; } = string.Empty;

    public string ZarrPlanUrl { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OgcCoveragesUrl { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WcsUrl { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageServerUrl { get; init; }
}
