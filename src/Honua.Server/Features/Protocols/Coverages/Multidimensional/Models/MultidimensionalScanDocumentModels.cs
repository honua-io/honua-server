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

internal sealed record MultidimensionalScanExtent(double MinX, double MinY, double MaxX, double MaxY);

internal sealed record MultidimensionalScanResolution(double X, double Y);

internal sealed record MultidimensionalScanTemporal(DateTimeOffset Start, DateTimeOffset End, long StepCount);

internal sealed record MultidimensionalScanVertical(double Min, double Max, long StepCount, string Units);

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

internal sealed record MultidimensionalScanChunkLayout(
    IReadOnlyList<long> ChunkShape,
    string Compression,
    bool ShuffleFilter);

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
