// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Domain;

public static class GeoZarrReasonCodes
{
    public const string UnsupportedConvention = "geozarr.convention.unsupported";
    public const string MalformedConvention = "geozarr.convention.malformed";
    public const string InvalidCrs = "geozarr.crs.invalid";
    public const string ConflictingCrs = "geozarr.crs.conflict";
    public const string InvalidTransform = "geozarr.transform.invalid";
    public const string InvalidSpatial = "geozarr.spatial.invalid";
    public const string SpatialMismatch = "geozarr.spatial.mismatch";
    public const string InvalidMultiscales = "geozarr.multiscales.invalid";
    public const string UnsafeAssetPath = "geozarr.asset.unsafe-path";
    public const string InvalidTileMatrixSet = "geozarr.tms.invalid";
}

public static class GeoZarrConventionIds
{
    public const string ProjUuid = "f17cb550-5864-4468-aeb7-f3180cfb622f";
    public const string SpatialUuid = "689b58e2-cf7b-45e0-9fff-9cfc0883d6b4";
    public const string MultiscalesUuid = "d35379db-88df-4056-af3a-620245f8e347";
}

public sealed record GeoZarrConventionDeclaration
{
    public string? Uuid { get; init; }

    public string? Name { get; init; }

    public string? SchemaUrl { get; init; }

    public string? SpecUrl { get; init; }

    public string? Description { get; init; }
}

public sealed record GeoZarrSpatialReference
{
    public string? ProjCode { get; init; }

    public string? ProjWkt2 { get; init; }

    public string? ProjJson { get; init; }

    public int ResolvedSrid { get; init; }

    public string[] SpatialDimensions { get; init; } = [];

    public double[]? AffineTransform { get; init; }

    public double[]? SpatialBbox { get; init; }

    public int[]? SpatialShape { get; init; }

    public string Registration { get; init; } = "pixel";
}

public sealed record GeoZarrMultiscaleLevel
{
    public required string AssetPath { get; init; }

    public string? DerivedFrom { get; init; }

    public string? ResamplingMethod { get; init; }

    public double[]? Scale { get; init; }

    public double[]? Translation { get; init; }

    public int[]? SpatialShape { get; init; }

    public double[]? SpatialTransform { get; init; }

    public double[]? SpatialBbox { get; init; }

    public double ResolutionX { get; init; }

    public double ResolutionY { get; init; }

    public string[] ArrayNames { get; init; } = [];
}

public sealed record GeoZarrMultiscales
{
    public required GeoZarrMultiscaleLevel[] Layout { get; init; }

    public string? ResamplingMethod { get; init; }

    public string? TileMatrixSetId { get; init; }
}

public sealed record GeoZarrTileMatrixDescriptor
{
    public required string Id { get; init; }

    public required string AssetPath { get; init; }

    public double ScaleDenominator { get; init; }

    public double CellSize { get; init; }

    public required double[] PointOfOrigin { get; init; }

    public int TileWidth { get; init; }

    public int TileHeight { get; init; }

    public long MatrixWidth { get; init; }

    public long MatrixHeight { get; init; }
}

public sealed record GeoZarrTileMatrixSetDescriptor
{
    public required string Id { get; init; }

    public string? Title { get; init; }

    public required string Crs { get; init; }

    public required string[] OrderedAxes { get; init; }

    public required GeoZarrTileMatrixDescriptor[] TileMatrices { get; init; }
}

public sealed record GeoZarrConventionsMetadata
{
    public GeoZarrConventionDeclaration[] Conventions { get; init; } = [];

    public required GeoZarrSpatialReference Spatial { get; init; }

    public GeoZarrMultiscales? Multiscales { get; init; }

    public GeoZarrTileMatrixSetDescriptor? TileMatrixSet { get; init; }
}
