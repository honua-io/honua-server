// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;

namespace Honua.Core.Features.Raster.Domain;

public enum ZarrFormatVersion
{
    V2 = 2,

    V3 = 3
}

public sealed record ZarrChunkKeyEncoding(string Separator, string Prefix, string RankZeroKey)
{
    public static ZarrChunkKeyEncoding V2 { get; } = new(".", string.Empty, "0");

    public static ZarrChunkKeyEncoding V3Default { get; } = new("/", "c", "c/0");
}

public sealed record ZarrPacking(double ScaleFactor, double AddOffset);

public sealed record ZarrArrayMetadata(
    string Name,
    ZarrFormatVersion ZarrFormat,
    string RelativePath,
    int[] Shape,
    int[] Chunks,
    string DataType,
    string Order,
    string? Compressor,
    object? FillValue,
    string[] DimensionNames,
    ZarrChunkKeyEncoding ChunkKeyEncoding)
{
    private const string UnpackedDataType = "<f8";

    public ZarrPacking? Packing { get; init; }

    // Subset reads return physical values, so a packed array is served as floating point with NaN nodata.
    public string ServedDataType => Packing is null ? DataType : UnpackedDataType;

    public object? ServedFillValue => Packing is null ? FillValue : double.NaN;

    public ZarrArrayMetadata(
        string Name,
        ZarrFormatVersion ZarrFormat,
        string RelativePath,
        int[] Shape,
        int[] Chunks,
        string DataType,
        string Order,
        string? Compressor,
        object? FillValue,
        string[] DimensionNames)
        : this(Name, ZarrFormat, RelativePath, Shape, Chunks, DataType, Order, Compressor, FillValue, DimensionNames, ZarrChunkKeyEncoding.V2)
    {
    }
}

public sealed record ZarrAxis(
    string Name,
    long Count,
    double[]? Coordinates,
    double Start,
    double End,
    string? Unit = null,
    string? Positive = null);

public sealed record ZarrStoreMetadata(
    ZarrFormatVersion ZarrFormat,
    int Srid,
    RasterExtent Extent,
    ZarrArrayMetadata[] Arrays,
    string? PrimaryVariable,
    string? SpatialXDimension,
    string? SpatialYDimension,
    string? TemporalDimension,
    TemporalExtent? Temporal = null,
    ZarrAxis[]? Axes = null,
    bool YAxisAscending = false)
{
    public ZarrAxis[] Axes { get; init; } = Axes ?? [];

    public GeoZarrConventionsMetadata? GeoZarr { get; init; }

    public bool EnrichedFromSource { get; init; }
}

public sealed record ZarrRegistration
{
    public required long Id { get; init; }

    public required int LayerId { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required CloudStorageProvider Provider { get; init; }

    public required string Bucket { get; init; }

    public required string RootPath { get; init; }

    public string? RootVersion { get; init; }

    public ZarrStoreMetadata? Metadata { get; init; }

    public ZarrStoreMetadata? RetainedMetadata { get; init; }

    public DateTimeOffset? MetadataScannedAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record ZarrRegistrationRequest
{
    public required int LayerId { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required CloudStorageProvider Provider { get; init; }

    public required string Bucket { get; init; }

    public required string RootPath { get; init; }
}

public readonly record struct ZarrMetadataUpdate(
    long RegistrationId,
    ZarrStoreMetadata Metadata,
    string? ExpectedRootVersion = null);

public readonly record struct ZarrRootVersionChange(
    long RegistrationId,
    string? RecordedRootVersion,
    string? ResolvedRootVersion);

public sealed record ZarrSubsetRequest
{
    public required string Variable { get; init; }

    public required int[] Start { get; init; }

    public required int[] Stop { get; init; }
}

public sealed record ZarrSubsetResult(
    string Variable,
    int[] Shape,
    string DataType,
    byte[] Data);
