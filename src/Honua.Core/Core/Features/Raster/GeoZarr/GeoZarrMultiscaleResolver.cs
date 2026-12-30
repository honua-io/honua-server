// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Raster.GeoZarr;

public readonly record struct GeoZarrResolutionTarget
{
    public string? RequestedVariable { get; init; }

    public required ZarrTileBounds Bounds { get; init; }

    public int? TargetPixelWidth { get; init; }

    public int? TargetPixelHeight { get; init; }
}

public sealed record GeoZarrSelectedLevel
{
    public required ZarrArrayMetadata Array { get; init; }

    public required string AssetPath { get; init; }

    public required RasterExtent Extent { get; init; }

    public required bool YAxisAscending { get; init; }

    public double ResolutionX { get; init; }

    public double ResolutionY { get; init; }
}

public sealed record GeoZarrTileMatrixSetInput
{
    public required GeoZarrSpatialReference Spatial { get; init; }

    public required RasterExtent Extent { get; init; }

    public required IReadOnlyList<GeoZarrMultiscaleLevel> Levels { get; init; }

    public required IReadOnlyList<ZarrArrayMetadata> Arrays { get; init; }

    public string? PreferredId { get; init; }

    public string? Title { get; init; }

    public string? PrimaryVariable { get; init; }
}

public static class GeoZarrMultiscaleResolver
{
    private const double OgcStandardPixelMeters = 0.00028;
    private const double GeographicMetersPerDegree = 2.0 * Math.PI * 6_378_137.0 / 360.0;

    public static GeoZarrSelectedLevel? SelectForTarget(
        ZarrStoreMetadata metadata,
        GeoZarrResolutionTarget target)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.GeoZarr?.Multiscales is not { Layout.Length: > 0 } multiscales)
        {
            return null;
        }

        var requested = target.RequestedVariable;
        if (!string.IsNullOrWhiteSpace(requested)
            && TryMatchExplicitOverviewArray(metadata, multiscales, requested) is { } explicitLevel)
        {
            return explicitLevel;
        }

        var selectedLevel = SelectLevelByResolution(multiscales.Layout, target);
        var array = ResolveArrayForLevel(metadata, selectedLevel, requested);
        if (array is null || !IsConfinedRelativePath(array.RelativePath))
        {
            return null;
        }

        return BuildSelectedLevel(metadata, selectedLevel, array);
    }

    public static GeoZarrTileMatrixSetDescriptor BuildTileMatrixSet(GeoZarrTileMatrixSetInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var srid = input.Spatial.ResolvedSrid > 0 ? input.Spatial.ResolvedSrid : (input.Extent.Srid ?? 0);
        var crsUri = FormatCrsUri(srid);
        var (xAxis, yAxis) = GeoZarrSpatialParser.ResolveAxisNames(input.Spatial.SpatialDimensions);
        var orderedAxes = new[] { xAxis ?? "x", yAxis ?? "y" };
        var origin = new[] { input.Extent.XMin, input.Extent.YMax };

        var sortedLevels = input.Levels
            .OrderByDescending(static level => Math.Sqrt(Math.Max(level.ResolutionX, 1e-18) * Math.Max(level.ResolutionY, 1e-18)))
            .ToArray();

        var matrices = new GeoZarrTileMatrixDescriptor[sortedLevels.Length];
        for (var i = 0; i < sortedLevels.Length; i++)
        {
            matrices[i] = BuildMatrix(sortedLevels[i], input, (i, srid, origin));
        }

        return new GeoZarrTileMatrixSetDescriptor
        {
            Id = string.IsNullOrWhiteSpace(input.PreferredId) ? $"GeoZarr_EPSG_{srid}" : input.PreferredId!,
            Title = input.Title ?? $"GeoZarr Tile Matrix Set (EPSG:{srid})",
            Crs = crsUri,
            OrderedAxes = orderedAxes,
            TileMatrices = matrices,
        };
    }

    private static GeoZarrMultiscaleLevel SelectLevelByResolution(
        GeoZarrMultiscaleLevel[] layout,
        GeoZarrResolutionTarget target)
    {
        if (target.TargetPixelWidth is not > 0 || target.TargetPixelHeight is not > 0)
        {
            return FindFinestLevel(layout);
        }

        var spanX = target.Bounds.MaxX - target.Bounds.MinX;
        var spanY = target.Bounds.MaxY - target.Bounds.MinY;
        if (!double.IsFinite(spanX) || !double.IsFinite(spanY) || spanX <= 0.0 || spanY <= 0.0)
        {
            return FindFinestLevel(layout);
        }

        var targetResX = spanX / target.TargetPixelWidth.Value;
        var targetResY = spanY / target.TargetPixelHeight.Value;
        var outputResolution = Math.Sqrt(targetResX * targetResY);

        var candidates = new (double ResolutionX, double ResolutionY)[layout.Length];
        for (var i = 0; i < layout.Length; i++)
        {
            candidates[i] = (layout[i].ResolutionX, layout[i].ResolutionY);
        }

        var bestIndex = OverviewLevelSelector.SelectByResolution(outputResolution, candidates);
        return bestIndex >= 0 ? layout[bestIndex] : FindFinestLevel(layout);
    }

    internal static int FindFinestLevelIndex(GeoZarrMultiscaleLevel[] layout)
    {
        var finestIndex = 0;
        var finestRes = GeometricResolution(layout[0]);
        for (var i = 1; i < layout.Length; i++)
        {
            var candidateRes = GeometricResolution(layout[i]);
            if (candidateRes > 0.0 && (finestRes <= 0.0 || candidateRes < finestRes))
            {
                finestIndex = i;
                finestRes = candidateRes;
            }
        }

        return finestIndex;
    }

    private static GeoZarrMultiscaleLevel FindFinestLevel(GeoZarrMultiscaleLevel[] layout)
        => layout[FindFinestLevelIndex(layout)];

    private static GeoZarrSelectedLevel? TryMatchExplicitOverviewArray(
        ZarrStoreMetadata metadata,
        GeoZarrMultiscales multiscales,
        string requestedVariable)
    {
        var trimmed = requestedVariable.Trim();
        var baseLevel = FindFinestLevel(multiscales.Layout);
        foreach (var level in multiscales.Layout)
        {
            if (ReferenceEquals(level, baseLevel)
                || !IsExplicitOverviewReference(level.AssetPath, trimmed)
                || !Array.Exists(level.ArrayNames, name => string.Equals(name, trimmed, StringComparison.Ordinal)))
            {
                continue;
            }

            var array = metadata.Arrays.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, trimmed, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(candidate.RelativePath)
                    || string.Equals(candidate.RelativePath, trimmed, StringComparison.Ordinal)));
            if (array is not null && IsConfinedRelativePath(array.RelativePath))
            {
                return BuildSelectedLevel(metadata, level, array);
            }
        }

        return null;
    }

    private static bool IsExplicitOverviewReference(string assetPath, string requestedVariable)
        => !string.IsNullOrEmpty(assetPath)
            && (string.Equals(requestedVariable, assetPath, StringComparison.Ordinal)
                || (requestedVariable.Length > assetPath.Length + 1
                    && requestedVariable.StartsWith(assetPath, StringComparison.Ordinal)
                    && requestedVariable[assetPath.Length] == '/'));

    private static ZarrArrayMetadata? ResolveArrayForLevel(
        ZarrStoreMetadata metadata,
        GeoZarrMultiscaleLevel level,
        string? requestedVariable)
    {
        var levelArrays = CollectLevelArrays(metadata.Arrays, level.ArrayNames);
        if (levelArrays.Count == 0)
        {
            return null;
        }

        var logicalName = ExtractLogicalVariableName(metadata.GeoZarr?.Multiscales?.Layout, requestedVariable);
        if (logicalName is null)
        {
            var primaryLogical = ExtractLogicalVariableName(metadata.GeoZarr?.Multiscales?.Layout, metadata.PrimaryVariable);
            return SelectDefaultLevelArray(levelArrays, primaryLogical, (metadata.SpatialXDimension, metadata.SpatialYDimension));
        }

        return levelArrays.FirstOrDefault(array =>
            MatchesLogicalVariable(array, logicalName)
            || string.Equals(array.RelativePath, level.AssetPath, StringComparison.Ordinal));
    }

    private static List<ZarrArrayMetadata> CollectLevelArrays(
        IReadOnlyList<ZarrArrayMetadata> arrays,
        string[] levelArrayNames)
    {
        var result = new List<ZarrArrayMetadata>(levelArrayNames.Length);
        foreach (var arrayName in levelArrayNames)
        {
            var array = arrays.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, arrayName, StringComparison.Ordinal));
            if (array is not null)
            {
                result.Add(array);
            }
        }

        return result;
    }

    private static ZarrArrayMetadata? SelectDefaultLevelArray(
        IReadOnlyList<ZarrArrayMetadata> levelArrays,
        string? primaryLogicalName,
        (string? XDim, string? YDim) axes)
    {
        if (levelArrays.Count == 0)
        {
            return null;
        }

        if (primaryLogicalName is not null)
        {
            var primaryMatch = levelArrays.FirstOrDefault(array => MatchesLogicalVariable(array, primaryLogicalName));
            if (primaryMatch is not null)
            {
                return primaryMatch;
            }
        }

        return GeoZarrLevelGeometryBuilder.SelectSpatialArray(levelArrays, axes);
    }

    private static bool MatchesLogicalVariable(ZarrArrayMetadata array, string logicalName)
        => string.Equals(array.Name, logicalName, StringComparison.Ordinal)
            || array.RelativePath.EndsWith("/" + logicalName, StringComparison.Ordinal);

    private static string? ExtractLogicalVariableName(
        IReadOnlyList<GeoZarrMultiscaleLevel>? layout,
        string? requestedVariable)
    {
        if (string.IsNullOrWhiteSpace(requestedVariable))
        {
            return null;
        }

        var trimmed = requestedVariable.Trim();
        var slash = trimmed.LastIndexOf('/');
        if (slash >= 0 && slash < trimmed.Length - 1)
        {
            return trimmed[(slash + 1)..];
        }

        if (layout?.Any(level =>
                string.Equals(level.AssetPath, trimmed, StringComparison.Ordinal)) == true)
        {
            return null;
        }

        return trimmed;
    }

    private static GeoZarrSelectedLevel BuildSelectedLevel(
        ZarrStoreMetadata metadata,
        GeoZarrMultiscaleLevel level,
        ZarrArrayMetadata array)
    {
        var extent = ResolveLevelExtent(metadata, level);
        var ascending = level.SpatialTransform is { Length: 6 } transform
            ? transform[4] > 0.0
            : metadata.YAxisAscending;

        return new GeoZarrSelectedLevel
        {
            Array = array,
            AssetPath = level.AssetPath,
            Extent = extent,
            YAxisAscending = ascending,
            ResolutionX = level.ResolutionX,
            ResolutionY = level.ResolutionY,
        };
    }

    private static RasterExtent ResolveLevelExtent(ZarrStoreMetadata metadata, GeoZarrMultiscaleLevel level)
    {
        if (level.SpatialBbox is { Length: 4 } bbox)
        {
            return new RasterExtent
            {
                XMin = bbox[0],
                YMin = bbox[1],
                XMax = bbox[2],
                YMax = bbox[3],
                Srid = metadata.Srid,
            };
        }

        if (level.SpatialTransform is { Length: 6 } transform && level.SpatialShape is { Length: 2 } shape)
        {
            var derived = GeoZarrSpatialParser.DeriveExtent(transform, shape, metadata.GeoZarr!.Spatial.Registration);
            return new RasterExtent
            {
                XMin = derived.MinX,
                YMin = derived.MinY,
                XMax = derived.MaxX,
                YMax = derived.MaxY,
                Srid = metadata.Srid,
            };
        }

        return metadata.Extent;
    }

    private static GeoZarrTileMatrixDescriptor BuildMatrix(
        GeoZarrMultiscaleLevel level,
        GeoZarrTileMatrixSetInput input,
        (int Index, int Srid, double[] Origin) context)
    {
        var cellSize = GeometricResolution(level);
        var levelArrays = CollectLevelArrays(input.Arrays, level.ArrayNames);
        var axes = GeoZarrSpatialParser.ResolveAxisNames(input.Spatial.SpatialDimensions);
        var primaryLogical = ExtractLogicalVariableName(input.Levels, input.PrimaryVariable);
        var array = SelectDefaultLevelArray(levelArrays, primaryLogical, axes);
        var height = level.SpatialShape is { Length: 2 } shape ? shape[0] : (array is { Shape.Length: >= 2 } ? array.Shape[^2] : 1);
        var width = level.SpatialShape is { Length: 2 } shapeW ? shapeW[1] : (array is { Shape.Length: >= 1 } ? array.Shape[^1] : 1);
        var tileHeight = array is { Chunks.Length: >= 2 } ? Math.Max(1, array.Chunks[^2]) : Math.Min(256, height);
        var tileWidth = array is { Chunks.Length: >= 1 } ? Math.Max(1, array.Chunks[^1]) : Math.Min(256, width);
        var origin = level.SpatialTransform is { Length: 6 } t ? new[] { t[2], t[5] } : context.Origin;

        return new GeoZarrTileMatrixDescriptor
        {
            Id = context.Index.ToString(CultureInfo.InvariantCulture),
            AssetPath = level.AssetPath,
            ScaleDenominator = ComputeScaleDenominator(cellSize, context.Srid),
            CellSize = cellSize,
            PointOfOrigin = origin,
            TileWidth = tileWidth,
            TileHeight = tileHeight,
            MatrixWidth = Math.Max(1L, (width + tileWidth - 1L) / tileWidth),
            MatrixHeight = Math.Max(1L, (height + tileHeight - 1L) / tileHeight),
        };
    }

    private static double ComputeScaleDenominator(double cellSize, int srid)
    {
        var metersPerPixel = GeographicSridClassifier.IsGeographicSrid(srid) ? cellSize * GeographicMetersPerDegree : cellSize;
        return metersPerPixel / OgcStandardPixelMeters;
    }

    private static double GeometricResolution(GeoZarrMultiscaleLevel level)
        => level.ResolutionX > 0.0 && level.ResolutionY > 0.0
            ? Math.Sqrt(level.ResolutionX * level.ResolutionY)
            : 0.0;

    private static string FormatCrsUri(int srid)
        => srid == 4326
            ? "http://www.opengis.net/def/crs/OGC/1.3/CRS84"
            : $"http://www.opengis.net/def/crs/EPSG/0/{srid.ToString(CultureInfo.InvariantCulture)}";

    private static bool IsConfinedRelativePath(string relativePath)
        => string.IsNullOrEmpty(relativePath) || GeoZarrMultiscalesParser.IsSafeAssetPath(relativePath);
}
