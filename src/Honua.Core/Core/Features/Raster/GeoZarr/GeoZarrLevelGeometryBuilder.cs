// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

internal sealed record GeoZarrLevelHydrationInput
{
    public required GeoZarrSpatialReference RootSpatial { get; init; }

    public required GeoZarrMultiscaleLevel Level { get; init; }

    public required GeoZarrLoadedLevelAssets Loaded { get; init; }

    public GeoZarrMultiscaleLevel? ParentLevel { get; init; }
}

internal static class GeoZarrLevelGeometryBuilder
{
    private enum SpatialAxisKind
    {
        X,
        Y,
    }

    public static (GeoZarrMultiscaleLevel Level, ZarrArrayMetadata SampleArray) HydrateLevelGeometry(
        GeoZarrLevelHydrationInput input)
    {
        var childSpatial = input.Loaded.Attributes is { ValueKind: JsonValueKind.Object } attrs
            ? GeoZarrSpatialParser.Parse(attrs)
            : null;
        var dims = childSpatial is { Dimensions.Length: 2 } ? childSpatial.Dimensions : input.RootSpatial.SpatialDimensions;
        var (xDim, yDim) = GeoZarrSpatialParser.ResolveAxisNames(dims);
        var sampleArray = SelectSpatialArray(input.Loaded.Arrays, (xDim, yDim));
        var actualShape = ExtractSpatialShape(sampleArray, xDim, yDim);
        ValidateDeclaredShape(childSpatial?.Shape ?? input.Level.SpatialShape, actualShape, input.Level.AssetPath);

        var initialTransform = childSpatial?.AffineTransform
            ?? input.Level.SpatialTransform
            ?? DeriveLevelTransform(input, actualShape);
        var explicitBbox = childSpatial?.Bbox ?? input.Level.SpatialBbox;
        var initialBbox = explicitBbox
            ?? (input.ParentLevel is null || initialTransform is null ? input.RootSpatial.SpatialBbox : null);
        var (transform, bbox) = ResolveAndValidateGeometry(initialTransform, initialBbox, (actualShape, input.RootSpatial.Registration));

        var hydrated = input.Level with
        {
            SpatialShape = actualShape,
            SpatialTransform = transform,
            SpatialBbox = bbox,
            ResolutionX = transform is not null ? Math.Abs(transform[0]) : 1.0,
            ResolutionY = transform is not null ? Math.Abs(transform[4]) : 1.0,
        };
        return (hydrated, sampleArray);
    }

    public static GeoZarrMultiscaleLevel ComputeSingleLevelGeometry(
        GeoZarrSpatialReference spatial,
        int[] actualShape,
        string assetPath)
    {
        var (transform, bbox) = ResolveAndValidateGeometry(
            spatial.AffineTransform,
            spatial.SpatialBbox,
            (actualShape, spatial.Registration));

        return new GeoZarrMultiscaleLevel
        {
            AssetPath = assetPath,
            SpatialShape = actualShape,
            SpatialTransform = transform,
            SpatialBbox = bbox,
            ResolutionX = transform is not null ? Math.Abs(transform[0]) : 1.0,
            ResolutionY = transform is not null ? Math.Abs(transform[4]) : 1.0,
        };
    }

    private static void ValidateDeclaredShape(int[]? declaredShape, int[] actualShape, string assetPath)
    {
        if (declaredShape is { Length: 2 }
            && (declaredShape[0] != actualShape[0] || declaredShape[1] != actualShape[1]))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.SpatialMismatch,
                $"GeoZarr multiscale asset '{assetPath}' spatial:shape does not match array dimensions.");
        }
    }

    private static (double[]? Transform, double[]? Bbox) ResolveAndValidateGeometry(
        double[]? transform,
        double[]? bbox,
        (int[] Shape, string Registration) target)
    {
        if (transform is not null && bbox is not null)
        {
            GeoZarrSpatialParser.ValidateTransformMatchesBbox(new GeoZarrSpatialCheckInput
            {
                Transform = transform,
                Shape = target.Shape,
                Bbox = bbox,
                Registration = target.Registration,
            });
        }

        if (bbox is null && transform is not null)
        {
            var derived = GeoZarrSpatialParser.DeriveExtent(transform, target.Shape, target.Registration);
            bbox = [derived.MinX, derived.MinY, derived.MaxX, derived.MaxY];
        }

        if (transform is null && bbox is not null)
        {
            transform = GeoZarrSpatialParser.DeriveNorthUpTransform(bbox, target.Shape);
        }

        return (transform, bbox);
    }

    public static GeoZarrSpatialReference MergeRootSpatial(
        GeoZarrSpatialReference rootSpatial,
        GeoZarrMultiscaleLevel referenceLevel)
        => rootSpatial with
        {
            AffineTransform = rootSpatial.AffineTransform ?? referenceLevel.SpatialTransform,
            SpatialBbox = rootSpatial.SpatialBbox ?? referenceLevel.SpatialBbox,
            SpatialShape = rootSpatial.SpatialShape ?? referenceLevel.SpatialShape,
        };

    public static RasterExtent BuildExtent(GeoZarrSpatialReference spatial, GeoZarrMultiscaleLevel level)
    {
        var bbox = level.SpatialBbox ?? spatial.SpatialBbox;
        if (bbox is { Length: 4 })
        {
            return new RasterExtent
            {
                XMin = bbox[0],
                YMin = bbox[1],
                XMax = bbox[2],
                YMax = bbox[3],
                Srid = spatial.ResolvedSrid,
            };
        }

        var shape = level.SpatialShape ?? [1, 1];
        return new RasterExtent
        {
            XMin = 0,
            YMin = 0,
            XMax = shape[1],
            YMax = shape[0],
            Srid = spatial.ResolvedSrid,
        };
    }

    public static ZarrArrayMetadata SelectSpatialArray(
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

    public static int[] ExtractSpatialShape(ZarrArrayMetadata array, string? xDim, string? yDim)
    {
        var xIdx = FindDimIndex(array, xDim, SpatialAxisKind.X);
        var yIdx = FindDimIndex(array, yDim, SpatialAxisKind.Y);
        if (xIdx >= 0 && yIdx >= 0)
        {
            return [array.Shape[yIdx], array.Shape[xIdx]];
        }

        if (array.Shape.Length >= 2)
        {
            return [array.Shape[^2], array.Shape[^1]];
        }

        throw ZarrSupportMatrix.Reject(
            GeoZarrReasonCodes.InvalidSpatial,
            $"GeoZarr array '{array.Name}' requires at least 2 dimensions for spatial mapping.");
    }

    private static double[]? DeriveLevelTransform(GeoZarrLevelHydrationInput input, int[] actualShape)
    {
        if (input.ParentLevel?.SpatialTransform is { Length: 6 } parentTransform)
        {
            if (input.Level.Scale is { Length: >= 2 } scale)
            {
                return DeriveExplicitScaleTransform(parentTransform, scale, input.Level.Translation);
            }

            if (input.ParentLevel.SpatialShape is { Length: 2 } parentShape
                && actualShape is { Length: 2 }
                && actualShape[0] > 0
                && actualShape[1] > 0)
            {
                return DeriveShapeRatioTransform(
                    parentTransform,
                    (parentShape, actualShape),
                    input.RootSpatial.Registration);
            }
        }

        return input.RootSpatial.AffineTransform;
    }

    private static double[] DeriveExplicitScaleTransform(
        double[] parentTransform,
        double[] scale,
        double[]? translation)
    {
        var scaleY = scale[^2];
        var scaleX = scale[^1];
        var tx = translation is { Length: >= 1 } trX ? trX[^1] : 0.0;
        var ty = translation is { Length: >= 2 } trY ? trY[^2] : 0.0;
        return
        [
            parentTransform[0] * scaleX,
            0.0,
            parentTransform[2] + (tx * parentTransform[0]),
            0.0,
            parentTransform[4] * scaleY,
            parentTransform[5] + (ty * parentTransform[4]),
        ];
    }

    private static double[] DeriveShapeRatioTransform(
        double[] parentTransform,
        (int[] Parent, int[] Child) shapes,
        string registration)
    {
        var scaleY = (double)shapes.Parent[0] / shapes.Child[0];
        var scaleX = (double)shapes.Parent[1] / shapes.Child[1];
        var childA = parentTransform[0] * scaleX;
        var childE = parentTransform[4] * scaleY;
        var isNode = string.Equals(registration, "node", StringComparison.Ordinal);
        var childC = isNode ? parentTransform[2] + (0.5 * (childA - parentTransform[0])) : parentTransform[2];
        var childF = isNode ? parentTransform[5] + (0.5 * (childE - parentTransform[4])) : parentTransform[5];
        return [childA, 0.0, childC, 0.0, childE, childF];
    }

    private static int FindDimIndex(ZarrArrayMetadata array, string? declared, SpatialAxisKind axis)
    {
        for (var i = 0; i < array.DimensionNames.Length; i++)
        {
            var name = array.DimensionNames[i];
            if (declared is not null)
            {
                if (string.Equals(name, declared, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }

                continue;
            }

            var lower = name.ToLowerInvariant();
            if (axis == SpatialAxisKind.X ? lower is "x" or "lon" or "longitude" : lower is "y" or "lat" or "latitude")
            {
                return i;
            }
        }

        return -1;
    }
}
