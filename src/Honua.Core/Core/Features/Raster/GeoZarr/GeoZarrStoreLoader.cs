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
        var allArrays = new List<ZarrArrayMetadata>();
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
            var levelArrays = AssignLogicalArrayNames(level.AssetPath, loaded.Arrays, i);
            allArrays.AddRange(levelArrays);

            var hydrated = GeoZarrLevelGeometryBuilder.HydrateLevelGeometry(new GeoZarrLevelHydrationInput
            {
                RootSpatial = input.ParsedRoot.Spatial,
                Level = level,
                Loaded = loaded,
                SampleArray = SelectSpatialArray(levelArrays, ResolveLevelAxes(loaded.Attributes, (xDim, yDim))),
                ParentLevel = ResolveParentLevel(level, resolvedByAsset, baseLevel),
            });

            hydratedLevels[i] = hydrated with { ArrayNames = levelArrays.Select(static a => a.Name).ToArray() };
            resolvedByAsset[level.AssetPath] = hydratedLevels[i];
            baseLevel ??= hydratedLevels[i];
        }

        return FinalizeMultiscaleStore(input, (allArrays, hydratedLevels), (xDim, yDim));
    }

    private static ZarrStoreMetadata FinalizeMultiscaleStore(
        GeoZarrHydrationInput input,
        (List<ZarrArrayMetadata> AllArrays, GeoZarrMultiscaleLevel[] Levels) hydrated,
        (string? XDim, string? YDim) axes)
    {
        var multiscales = input.ParsedRoot.Multiscales!;
        var finestLevel = SelectFinestLevel(hydrated.Levels);
        var effectiveSpatial = GeoZarrLevelGeometryBuilder.MergeRootSpatial(input.ParsedRoot.Spatial, finestLevel);
        var extent = GeoZarrLevelGeometryBuilder.BuildExtent(effectiveSpatial, finestLevel);
        var yAscending = finestLevel.SpatialTransform is { Length: 6 } tf && tf[4] > 0.0;
        var tms = input.ParsedRoot.TileMatrixSet ?? GeoZarrMultiscaleResolver.BuildTileMatrixSet(new GeoZarrTileMatrixSetInput
        {
            Spatial = effectiveSpatial,
            Extent = extent,
            Levels = hydrated.Levels,
            Arrays = hydrated.AllArrays,
            PreferredId = multiscales.TileMatrixSetId,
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
        var primary = ResolvePrimaryArray(input.RootAttributes, arrays, (xDim, yDim));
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
        });

        return BuildStoreMetadata(new StoreBuildInput
        {
            Hydration = input,
            Arrays = arrays,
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

    private static ZarrArrayMetadata[] AssignLogicalArrayNames(
        string assetPath,
        ZarrArrayMetadata[] loadedArrays,
        int levelIndex)
    {
        var result = new ZarrArrayMetadata[loadedArrays.Length];
        var prefix = assetPath + "/";
        for (var i = 0; i < loadedArrays.Length; i++)
        {
            var array = loadedArrays[i];
            var logicalName = levelIndex == 0 && array.RelativePath.StartsWith(prefix, StringComparison.Ordinal)
                ? array.RelativePath[prefix.Length..]
                : array.Name;
            result[i] = array with { Name = logicalName };
        }

        return result;
    }

    private static ZarrStoreMetadata BuildStoreMetadata(StoreBuildInput input)
    {
        var primary = ResolvePrimaryArray(input.Hydration.RootAttributes, input.Arrays, (input.XDim, input.YDim));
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

    private static GeoZarrMultiscaleLevel SelectFinestLevel(GeoZarrMultiscaleLevel[] levels)
        => levels.OrderBy(static level => Math.Sqrt(Math.Max(level.ResolutionX, 1e-18) * Math.Max(level.ResolutionY, 1e-18))).First();

    private static ZarrArrayMetadata ResolvePrimaryArray(
        JsonElement rootAttributes,
        List<ZarrArrayMetadata> arrays,
        (string? XDim, string? YDim) axes)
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

        return SelectSpatialArray(arrays, axes);
    }

    private static (string? XDim, string? YDim) ResolveLevelAxes(
        JsonElement? childAttributes,
        (string? XDim, string? YDim) rootAxes)
    {
        if (childAttributes is { ValueKind: JsonValueKind.Object } attrs)
        {
            var childSpatial = GeoZarrSpatialParser.Parse(attrs);
            if (childSpatial.Dimensions.Length == 2)
            {
                return GeoZarrSpatialParser.ResolveAxisNames(childSpatial.Dimensions);
            }
        }

        return rootAxes;
    }

    private static ZarrArrayMetadata SelectSpatialArray(
        IReadOnlyList<ZarrArrayMetadata> arrays,
        (string? XDim, string? YDim) axes)
    {
        if (axes.XDim is not null && axes.YDim is not null)
        {
            var matchingDeclared = arrays.FirstOrDefault(array => HasDeclaredSpatialDimensions(array, axes.XDim, axes.YDim));
            if (matchingDeclared is not null)
            {
                return matchingDeclared;
            }
        }

        return arrays.FirstOrDefault(static array => array.Shape.Length >= 2) ?? arrays[0];
    }

    private static bool HasDeclaredSpatialDimensions(ZarrArrayMetadata array, string xDim, string yDim)
    {
        if (array.Shape.Length < 2)
        {
            return false;
        }

        var hasX = array.DimensionNames.Any(name => string.Equals(name, xDim, StringComparison.OrdinalIgnoreCase));
        var hasY = array.DimensionNames.Any(name => string.Equals(name, yDim, StringComparison.OrdinalIgnoreCase));
        return hasX && hasY;
    }
}
