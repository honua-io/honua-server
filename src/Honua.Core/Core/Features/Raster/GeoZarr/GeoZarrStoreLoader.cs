// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

internal sealed record GeoZarrHydrationInput
{
    public required GeoZarrReadContext Context { get; init; }

    public required JsonElement RootAttributes { get; init; }

    public required GeoZarrConventionsMetadata ParsedRoot { get; init; }

    public List<ZarrArrayMetadata>? SingleScaleArrays { get; init; }
}

internal static class GeoZarrStoreLoader
{
    private sealed record StoreBuildInput
    {
        public required GeoZarrHydrationInput Hydration { get; init; }

        public required List<ZarrArrayMetadata> Arrays { get; init; }

        public required ZarrArrayMetadata Primary { get; init; }

        public required RasterExtent Extent { get; init; }

        public string? XDim { get; init; }

        public string? YDim { get; init; }

        public bool YAscending { get; init; }

        public required GeoZarrConventionsMetadata GeoZarr { get; init; }
    }

    public static async Task<ZarrStoreMetadata> HydrateAsync(
        GeoZarrHydrationInput input,
        CancellationToken cancellationToken)
    {
        if (input.ParsedRoot.Multiscales is { Layout.Length: > 0 })
        {
            return await HydrateMultiscaleAsync(input, cancellationToken).ConfigureAwait(false);
        }

        var arrays = input.SingleScaleArrays ?? [];
        if (arrays.Count == 0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidSpatial,
                "GeoZarr store contains no arrays.");
        }

        return BuildSingleScaleMetadata(input, arrays);
    }

    private static async Task<ZarrStoreMetadata> HydrateMultiscaleAsync(
        GeoZarrHydrationInput input,
        CancellationToken cancellationToken)
    {
        var multiscales = input.ParsedRoot.Multiscales!;
        var rootCrs = GeoZarrCrsParser.Parse(input.RootAttributes);
        var (xDim, yDim) = GeoZarrSpatialParser.ResolveAxisNames(input.ParsedRoot.Spatial.SpatialDimensions);
        var loadedArraysByLevel = new ZarrArrayMetadata[multiscales.Layout.Length][];
        var sampleArraysByLevel = new ZarrArrayMetadata[multiscales.Layout.Length];
        var hydratedLevels = new GeoZarrMultiscaleLevel[multiscales.Layout.Length];
        var resolvedByAsset = new Dictionary<string, GeoZarrMultiscaleLevel>(StringComparer.Ordinal);
        GeoZarrMultiscaleLevel? baseLevel = null;

        for (var i = 0; i < multiscales.Layout.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var level = multiscales.Layout[i];
            var loaded = await GeoZarrStoreAssetReader
                .ReadLevelAssetsAsync(input.Context, level.AssetPath, cancellationToken)
                .ConfigureAwait(false);
            ValidateLevel(input.Context.Format, rootCrs, (level.AssetPath, loaded));
            loadedArraysByLevel[i] = loaded.Arrays;
            var (hydrated, sampleArray) = GeoZarrLevelGeometryBuilder.HydrateLevelGeometry(new GeoZarrLevelHydrationInput
            {
                RootSpatial = input.ParsedRoot.Spatial,
                Level = level,
                Loaded = loaded,
                ParentLevel = ResolveParentLevel(level, resolvedByAsset, baseLevel),
            });
            hydratedLevels[i] = hydrated;
            sampleArraysByLevel[i] = sampleArray;
            resolvedByAsset[level.AssetPath] = hydrated;
            baseLevel ??= hydrated;
        }

        var assigned = AssignMultiscaleLogicalArrayNames(hydratedLevels, loadedArraysByLevel, sampleArraysByLevel);
        return FinalizeMultiscaleStore(input, (assigned.AllArrays, hydratedLevels, assigned.FinestLevelIndex, assigned.DefaultPrimary), (xDim, yDim));
    }

    private static ZarrStoreMetadata FinalizeMultiscaleStore(
        GeoZarrHydrationInput input,
        (List<ZarrArrayMetadata> AllArrays, GeoZarrMultiscaleLevel[] Levels, int FinestLevelIndex, ZarrArrayMetadata? DefaultPrimary) hydrated,
        (string? XDim, string? YDim) axes)
    {
        var multiscales = input.ParsedRoot.Multiscales!;
        var finestLevel = hydrated.Levels[hydrated.FinestLevelIndex];
        var effectiveSpatial = GeoZarrLevelGeometryBuilder.MergeRootSpatial(input.ParsedRoot.Spatial, finestLevel);
        var extent = GeoZarrLevelGeometryBuilder.BuildExtent(effectiveSpatial, finestLevel);
        var yAscending = finestLevel.SpatialTransform is { Length: 6 } tf && tf[4] > 0.0;
        var primary = ResolvePrimaryArray(input.RootAttributes, hydrated.AllArrays, (hydrated.DefaultPrimary, axes.XDim, axes.YDim));
        var tms = input.ParsedRoot.TileMatrixSet ?? GeoZarrMultiscaleResolver.BuildTileMatrixSet(new GeoZarrTileMatrixSetInput
        {
            Spatial = effectiveSpatial,
            Extent = extent,
            Levels = hydrated.Levels,
            Arrays = hydrated.AllArrays,
            PreferredId = multiscales.TileMatrixSetId,
            PrimaryVariable = primary.Name,
        });

        var geoZarr = input.ParsedRoot with
        {
            Spatial = effectiveSpatial,
            Multiscales = multiscales with { Layout = hydrated.Levels },
            TileMatrixSet = tms,
        };

        return BuildStoreMetadata(new StoreBuildInput
        {
            Hydration = input,
            Arrays = hydrated.AllArrays,
            Primary = primary,
            Extent = extent,
            XDim = axes.XDim,
            YDim = axes.YDim,
            YAscending = yAscending,
            GeoZarr = geoZarr,
        });
    }

    private static ZarrStoreMetadata BuildSingleScaleMetadata(
        GeoZarrHydrationInput input,
        List<ZarrArrayMetadata> arrays)
    {
        var spatial = input.ParsedRoot.Spatial;
        var (xDim, yDim) = GeoZarrSpatialParser.ResolveAxisNames(spatial.SpatialDimensions);
        var primary = ResolvePrimaryArray(input.RootAttributes, arrays, (null, xDim, yDim));
        var actualShape = GeoZarrLevelGeometryBuilder.ExtractSpatialShape(primary, xDim, yDim);
        ValidateDeclaredSpatialShape(spatial.SpatialShape, actualShape);

        var assetName = primary.RelativePath.Length > 0 ? primary.RelativePath : primary.Name;
        var syntheticLevel = GeoZarrLevelGeometryBuilder.ComputeSingleLevelGeometry(spatial, actualShape, assetName);
        var effectiveSpatial = GeoZarrLevelGeometryBuilder.MergeRootSpatial(spatial, syntheticLevel);
        var extent = GeoZarrLevelGeometryBuilder.BuildExtent(effectiveSpatial, syntheticLevel);
        var yAscending = syntheticLevel.SpatialTransform is { Length: 6 } tf && tf[4] > 0.0;
        var tms = input.ParsedRoot.TileMatrixSet ?? GeoZarrMultiscaleResolver.BuildTileMatrixSet(new GeoZarrTileMatrixSetInput
        {
            Spatial = effectiveSpatial,
            Extent = extent,
            Levels = [syntheticLevel with { ArrayNames = [primary.Name] }],
            Arrays = arrays,
            PrimaryVariable = primary.Name,
        });

        return BuildStoreMetadata(new StoreBuildInput
        {
            Hydration = input,
            Arrays = arrays,
            Primary = primary,
            Extent = extent,
            XDim = xDim,
            YDim = yDim,
            YAscending = yAscending,
            GeoZarr = input.ParsedRoot with { Spatial = effectiveSpatial, TileMatrixSet = tms },
        });
    }

    private static void ValidateDeclaredSpatialShape(int[]? declaredShape, int[] actualShape)
    {
        if (declaredShape is { Length: 2 }
            && (declaredShape[0] != actualShape[0] || declaredShape[1] != actualShape[1]))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.SpatialMismatch,
                $"GeoZarr spatial:shape [{declaredShape[0]},{declaredShape[1]}] does not match array shape [{actualShape[0]},{actualShape[1]}].");
        }
    }

    private static GeoZarrMultiscaleLevel? ResolveParentLevel(
        GeoZarrMultiscaleLevel level,
        Dictionary<string, GeoZarrMultiscaleLevel> resolvedByAsset,
        GeoZarrMultiscaleLevel? baseLevel)
        => level.DerivedFrom is not null && resolvedByAsset.TryGetValue(level.DerivedFrom, out var parent)
            ? parent
            : baseLevel;

    private static void ValidateLevel(
        ZarrFormatVersion format,
        ParsedGeoZarrCrs rootCrs,
        (string AssetPath, GeoZarrLoadedLevelAssets Loaded) level)
    {
        if (format == ZarrFormatVersion.V2)
        {
            ZarrMetadataExtractor.ValidateV2Contract(level.Loaded.Arrays);
        }

        if (level.Loaded.Attributes is not { ValueKind: JsonValueKind.Object } childAttrs)
        {
            return;
        }

        _ = GeoZarrMetadataParser.ParseConventions(childAttrs);
        var childCrs = GeoZarrCrsParser.Parse(childAttrs);
        GeoZarrCrsParser.EnsureChildCompatible(rootCrs, childCrs, level.AssetPath);
        _ = GeoZarrSpatialParser.Parse(childAttrs);
    }

    private static (List<ZarrArrayMetadata> AllArrays, int FinestLevelIndex, ZarrArrayMetadata? DefaultPrimary)
        AssignMultiscaleLogicalArrayNames(
            GeoZarrMultiscaleLevel[] hydratedLevels,
            ZarrArrayMetadata[][] loadedArraysByLevel,
            ZarrArrayMetadata[] sampleArraysByLevel)
    {
        var finestLevelIndex = GeoZarrMultiscaleResolver.FindFinestLevelIndex(hydratedLevels);
        var allArrays = new List<ZarrArrayMetadata>();
        ZarrArrayMetadata? defaultPrimary = null;
        for (var i = 0; i < hydratedLevels.Length; i++)
        {
            var levelArrays = i == finestLevelIndex
                ? StripFinestAssetPrefix(hydratedLevels[i].AssetPath, loadedArraysByLevel[i])
                : loadedArraysByLevel[i];
            if (i == finestLevelIndex && levelArrays.Length > 0)
            {
                var sampleIndex = Array.IndexOf(loadedArraysByLevel[i], sampleArraysByLevel[i]);
                defaultPrimary = sampleIndex >= 0 ? levelArrays[sampleIndex] : levelArrays[0];
            }

            allArrays.AddRange(levelArrays);
            hydratedLevels[i] = hydratedLevels[i] with { ArrayNames = levelArrays.Select(static a => a.Name).ToArray() };
        }

        return (allArrays, finestLevelIndex, defaultPrimary);
    }

    private static ZarrArrayMetadata[] StripFinestAssetPrefix(
        string assetPath,
        ZarrArrayMetadata[] loadedArrays)
    {
        var result = new ZarrArrayMetadata[loadedArrays.Length];
        var prefix = assetPath + "/";
        for (var i = 0; i < loadedArrays.Length; i++)
        {
            var array = loadedArrays[i];
            var logicalName = array.RelativePath.StartsWith(prefix, StringComparison.Ordinal)
                ? array.RelativePath[prefix.Length..]
                : array.Name;
            result[i] = array with { Name = logicalName };
        }

        return result;
    }

    private static ZarrStoreMetadata BuildStoreMetadata(StoreBuildInput input)
    {
        var primary = input.Primary;
        var xDim = input.XDim ?? (primary.DimensionNames.Length >= 1 ? primary.DimensionNames[^1] : null);
        var yDim = input.YDim ?? (primary.DimensionNames.Length >= 2 ? primary.DimensionNames[^2] : null);
        var temporalAndAxes = ZarrMetadataExtractor.ResolveTemporalAndAdditionalAxes(
            input.Hydration.RootAttributes, (xDim, yDim), input.Arrays);

        return new ZarrStoreMetadata(
            ZarrFormat: input.Hydration.Context.Format,
            Srid: input.GeoZarr.Spatial.ResolvedSrid,
            Extent: input.Extent,
            Arrays: [.. input.Arrays],
            PrimaryVariable: primary.Name,
            SpatialXDimension: xDim,
            SpatialYDimension: yDim,
            TemporalDimension: temporalAndAxes.TemporalDimension,
            Temporal: temporalAndAxes.Temporal,
            Axes: temporalAndAxes.Axes,
            YAxisAscending: input.YAscending)
        {
            GeoZarr = input.GeoZarr,
        };
    }

    private static ZarrArrayMetadata ResolvePrimaryArray(
        JsonElement rootAttributes,
        List<ZarrArrayMetadata> arrays,
        (ZarrArrayMetadata? DefaultPrimary, string? XDim, string? YDim) fallback)
    {
        var declared = rootAttributes.ValueKind == JsonValueKind.Object
            && rootAttributes.TryGetProperty("primary_variable", out var el)
            && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
        if (!string.IsNullOrWhiteSpace(declared))
        {
            var match = arrays.FirstOrDefault(array => string.Equals(array.Name, declared, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }
        }

        return fallback.DefaultPrimary
            ?? GeoZarrLevelGeometryBuilder.SelectSpatialArray(arrays, (fallback.XDim, fallback.YDim));
    }
}
