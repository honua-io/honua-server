// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.GeoZarr;

public sealed record GeoZarrResolutionLevelDescriptor
{
    public required string AssetPath { get; init; }

    public int[]? Shape { get; init; }

    public double ResolutionX { get; init; }

    public double ResolutionY { get; init; }

    public string? ResamplingMethod { get; init; }

    public string? DerivedFrom { get; init; }
}

public sealed record GeoZarrDiscoveryMetadata
{
    public const string StacProjectionExtensionUri = "https://stac-extensions.github.io/projection/v2.0.0/schema.json";

    public required string ProjCode { get; init; }

    public int? ProjEpsg { get; init; }

    public string? ProjWkt2 { get; init; }

    public double[]? ProjTransform { get; init; }

    public required double[] ProjBbox { get; init; }

    public required string[] SpatialDimensions { get; init; }

    public required string Registration { get; init; }

    public required string[] AssetRoles { get; init; }

    public required string[] StacExtensions { get; init; }

    public required GeoZarrResolutionLevelDescriptor[] ResolutionLevels { get; init; }

    public GeoZarrTileMatrixSetDescriptor? TileMatrixSet { get; init; }
}

public static class GeoZarrDiscoveryProjection
{
    private static readonly string[] DefaultAssetRoles = ["data", "geozarr"];

    public static GeoZarrDiscoveryMetadata? Project(ZarrStoreMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.GeoZarr is not { } geoZarr)
        {
            return null;
        }

        var srid = geoZarr.Spatial.ResolvedSrid > 0 ? geoZarr.Spatial.ResolvedSrid : metadata.Srid;
        var projCode = geoZarr.Spatial.ProjCode
            ?? (srid > 0 ? $"EPSG:{srid.ToString(CultureInfo.InvariantCulture)}" : "EPSG:0");
        var bbox = geoZarr.Spatial.SpatialBbox
            ?? [metadata.Extent.XMin, metadata.Extent.YMin, metadata.Extent.XMax, metadata.Extent.YMax];

        var levels = BuildResolutionLevels(metadata, geoZarr);
        var dimensions = geoZarr.Spatial.SpatialDimensions.Length == 2
            ? geoZarr.Spatial.SpatialDimensions
            : BuildFallbackDimensions(metadata);

        return new GeoZarrDiscoveryMetadata
        {
            ProjCode = projCode,
            ProjEpsg = srid > 0 ? srid : null,
            ProjWkt2 = geoZarr.Spatial.ProjWkt2,
            ProjTransform = geoZarr.Spatial.AffineTransform,
            ProjBbox = bbox,
            SpatialDimensions = dimensions,
            Registration = geoZarr.Spatial.Registration,
            AssetRoles = [.. DefaultAssetRoles],
            StacExtensions = [GeoZarrDiscoveryMetadata.StacProjectionExtensionUri],
            ResolutionLevels = levels,
            TileMatrixSet = geoZarr.TileMatrixSet,
        };
    }

    private static GeoZarrResolutionLevelDescriptor[] BuildResolutionLevels(
        ZarrStoreMetadata metadata,
        GeoZarrConventionsMetadata geoZarr)
    {
        if (geoZarr.Multiscales is { Layout.Length: > 0 } multiscales)
        {
            return multiscales.Layout.Select(static level => new GeoZarrResolutionLevelDescriptor
            {
                AssetPath = level.AssetPath,
                Shape = level.SpatialShape,
                ResolutionX = level.ResolutionX,
                ResolutionY = level.ResolutionY,
                ResamplingMethod = level.ResamplingMethod,
                DerivedFrom = level.DerivedFrom,
            }).ToArray();
        }

        return BuildSingleScaleResolutionLevels(metadata, geoZarr);
    }

    private static GeoZarrResolutionLevelDescriptor[] BuildSingleScaleResolutionLevels(
        ZarrStoreMetadata metadata,
        GeoZarrConventionsMetadata geoZarr)
    {
        var primary = metadata.Arrays.FirstOrDefault(array =>
            string.Equals(array.Name, metadata.PrimaryVariable, StringComparison.Ordinal))
            ?? metadata.Arrays.FirstOrDefault();
        if (primary is null)
        {
            return [];
        }

        var height = primary.Shape.Length >= 2 ? primary.Shape[^2] : 1;
        var width = primary.Shape.Length >= 1 ? primary.Shape[^1] : 1;
        var resX = geoZarr.Spatial.AffineTransform is { Length: 6 } t
            ? Math.Abs(t[0])
            : (metadata.Extent.XMax - metadata.Extent.XMin) / Math.Max(1, width);
        var resY = geoZarr.Spatial.AffineTransform is { Length: 6 } ty
            ? Math.Abs(ty[4])
            : (metadata.Extent.YMax - metadata.Extent.YMin) / Math.Max(1, height);

        return
        [
            new GeoZarrResolutionLevelDescriptor
            {
                AssetPath = string.IsNullOrEmpty(primary.RelativePath) ? primary.Name : primary.RelativePath,
                Shape = [height, width],
                ResolutionX = resX,
                ResolutionY = resY,
            },
        ];
    }

    private static string[] BuildFallbackDimensions(ZarrStoreMetadata metadata)
        => [metadata.SpatialYDimension ?? "y", metadata.SpatialXDimension ?? "x"];
}
