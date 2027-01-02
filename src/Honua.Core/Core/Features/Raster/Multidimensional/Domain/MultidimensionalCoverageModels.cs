// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Multidimensional.Domain;

[JsonConverter(typeof(JsonStringEnumConverter<MultidimensionalCoverageFormat>))]
public enum MultidimensionalCoverageFormat
{
    CloudOptimizedHdf5 = 1,

    NetCdf4 = 2,

    Grib = 3
}

public sealed record MultidimensionalCoverageRegistration
{
    public required long Id { get; init; }

    public required int LayerId { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required MultidimensionalCoverageFormat Format { get; init; }

    public required CloudStorageProvider Provider { get; init; }

    public required string Bucket { get; init; }

    public required string ObjectKey { get; init; }

    public required IReadOnlyList<string> Variables { get; init; }

    public MultidimensionalCoverageMetadata? Metadata { get; init; }

    public DateTimeOffset? MetadataScannedAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record MultidimensionalCoverageRegistrationRequest
{
    public required int LayerId { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required MultidimensionalCoverageFormat Format { get; init; }

    public required CloudStorageProvider Provider { get; init; }

    public required string Bucket { get; init; }

    public required string ObjectKey { get; init; }

    public required IReadOnlyList<string> Variables { get; init; }
}

public sealed record MultidimensionalCoverageMetadata
{
    public required MultidimensionalCoverageFormat Format { get; init; }

    public required int Srid { get; init; }

    public RasterExtent? Extent { get; init; }

    public (double X, double Y) Resolution { get; init; }

    public TemporalExtent? Temporal { get; init; }

    public VerticalExtent? Vertical { get; init; }

    public bool YAxisAscending { get; init; }

    public bool HasYAxisOrientation { get; init; }

    public required IReadOnlyList<MultidimensionalCoverageVariable> Variables { get; init; }

    public CoverageSampleStatistics? Statistics { get; init; }

    public IReadOnlyList<MultidimensionalCoverageGroup>? Groups { get; init; }

    public MultidimensionalCoverageConventions? Conventions { get; init; }

    public IReadOnlyList<MultidimensionalCoverageOmission>? Omissions { get; init; }

    public MultidimensionalDerivedZarrReference? DerivedZarr { get; init; }

    public MultidimensionalCoverageProblem? LastScanProblem { get; init; }

    public MultidimensionalCoverageProblem? DerivedZarrProblem { get; init; }

    public string? LastScanJobId { get; init; }
}

public sealed record MultidimensionalCoverageGroup
{
    public required string Path { get; init; }

    public required string Name { get; init; }

    public string? ParentPath { get; init; }

    public IReadOnlyList<MultidimensionalCoverageDimension> Dimensions { get; init; } = [];

    public IReadOnlyList<string> Variables { get; init; } = [];

    public IReadOnlyList<string> ChildGroups { get; init; } = [];
}

public sealed record MultidimensionalCoverageConventions
{
    public string? RawConventions { get; init; }

    public string? CfVersion { get; init; }

    public MultidimensionalCrsConvention? Crs { get; init; }

    public MultidimensionalTemporalConvention? Temporal { get; init; }

    public MultidimensionalVerticalConvention? Vertical { get; init; }
}

public sealed record MultidimensionalCrsConvention
{
    public int? Srid { get; init; }

    public string? Authority { get; init; }

    public string? Code { get; init; }

    public string? Name { get; init; }

    public string? Source { get; init; }

    public string? GridMappingName { get; init; }

    public string? WktSummary { get; init; }
}

public sealed record MultidimensionalTemporalConvention
{
    public string? CoordinateName { get; init; }

    public string? Units { get; init; }

    public string? Calendar { get; init; }

    public string? StandardName { get; init; }
}

public sealed record MultidimensionalVerticalConvention
{
    public string? CoordinateName { get; init; }

    public string? Units { get; init; }

    public string? Positive { get; init; }

    public string? StandardName { get; init; }
}

public sealed record MultidimensionalCoverageOmission
{
    public required string Code { get; init; }

    public required string Category { get; init; }

    public required string Target { get; init; }

    public required string Reason { get; init; }
}

public sealed record MultidimensionalDerivedZarrReference
{
    public required long ZarrStoreId { get; init; }

    public required string Version { get; init; }

    public string? RootVersion { get; init; }

    public string? ZarrFormat { get; init; }

    public string? PrimaryVariable { get; init; }

    public DateTimeOffset? RecordedAt { get; init; }
}

public sealed record MultidimensionalCoverageProblem
{
    public required string Code { get; init; }

    public required string Title { get; init; }

    public required string Detail { get; init; }

    public string? ZarrReasonCode { get; init; }
}

public sealed record MultidimensionalCoverageVariable(
    string Name,
    string DataType,
    IReadOnlyList<MultidimensionalCoverageDimension> Dimensions,
    MultidimensionalChunkLayout? ChunkLayout,
    string? Units,
    string? LongName,
    string? StandardName,
    double? NoData)
{
    public string GroupPath { get; init; } = "/";

    public string? FullName { get; init; }
}

public enum MultidimensionalAxisKind
{
    Unknown = 0,

    HorizontalX = 1,

    HorizontalY = 2,

    Temporal = 3,

    Vertical = 4,
}

public sealed record MultidimensionalCoverageDimension(string Name, long Size)
{
    public MultidimensionalAxisKind Axis { get; init; }
}

public sealed record CoverageSampleStatistics(
    double Minimum,
    double Maximum,
    double? Mean,
    double? StandardDeviation);

public sealed record MultidimensionalChunkLayout(
    IReadOnlyList<long> ChunkShape,
    string Compression,
    bool ShuffleFilter);

public sealed record TemporalExtent(DateTimeOffset Start, DateTimeOffset End, long StepCount)
{
    public DateTimeOffset[]? StoredInstants { get; init; }

    public static TemporalExtent FromStoredInstants(DateTimeOffset[] instants)
    {
        ArgumentNullException.ThrowIfNull(instants);
        if (instants.Length == 0)
        {
            throw new ArgumentException("At least one instant is required.", nameof(instants));
        }

        return new TemporalExtent(instants.Min(), instants.Max(), instants.Length)
        {
            StoredInstants = instants
        };
    }

    public static bool IsEvenlySpacedAscending(DateTimeOffset[] instants)
    {
        const double RelativeTolerance = 1e-6;
        if (instants is null || instants.Length == 0)
        {
            return false;
        }

        if (instants.Length == 1)
        {
            return true;
        }

        var totalTicks = (double)(instants[^1] - instants[0]).Ticks;
        if (totalTicks <= 0)
        {
            return false;
        }

        var expectedStep = totalTicks / (instants.Length - 1);
        for (var i = 1; i < instants.Length; i++)
        {
            var gap = (double)(instants[i] - instants[i - 1]).Ticks;
            if (gap <= 0 || Math.Abs(gap - expectedStep) > expectedStep * RelativeTolerance)
            {
                return false;
            }
        }

        return true;
    }
}

public sealed record VerticalExtent(double Min, double Max, long StepCount, string Units)
{
    private static readonly HashSet<string> RecognizedDimensionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "z", "level", "levels", "lev", "plev", "depth", "altitude", "alt",
        "height", "elevation", "elev", "pressure", "stdz", "isobaric", "sigma", "hybrid", "eta",
    };

    public double[]? StoredLevels { get; init; }

    public string? DimensionName { get; init; }

    public static bool IsRecognizedDimensionName(string? name)
        => !string.IsNullOrWhiteSpace(name) && RecognizedDimensionNames.Contains(name.Trim());

    public static VerticalExtent FromStoredLevels(double[] levels, string units, string? dimensionName = null)
    {
        ArgumentNullException.ThrowIfNull(levels);
        return new VerticalExtent(levels.Min(), levels.Max(), levels.Length, units)
        {
            StoredLevels = levels,
            DimensionName = string.IsNullOrWhiteSpace(dimensionName) ? null : dimensionName,
        };
    }
}
