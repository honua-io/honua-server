// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

internal sealed record ParsedGeoZarrSpatial
{
    public string[] Dimensions { get; init; } = [];

    public double[]? AffineTransform { get; init; }

    public double[]? Bbox { get; init; }

    public int[]? Shape { get; init; }

    public string Registration { get; init; } = "pixel";
}

internal enum GeoZarrYAxisDirection
{
    Descending,
    Ascending,
}

internal readonly record struct GeoZarrDerivedExtent
{
    public required double MinX { get; init; }

    public required double MinY { get; init; }

    public required double MaxX { get; init; }

    public required double MaxY { get; init; }

    public required GeoZarrYAxisDirection YAxisDirection { get; init; }
}

internal readonly record struct GeoZarrSpatialCheckInput
{
    public required double[] Transform { get; init; }

    public required int[] Shape { get; init; }

    public required double[] Bbox { get; init; }

    public required string Registration { get; init; }
}

internal static class GeoZarrSpatialParser
{
    private const double AxisAlignmentTolerance = 1e-12;
    private const double BboxRelativeTolerance = 1e-4;
    private const double BboxAbsoluteTolerance = 1e-6;

    public static ParsedGeoZarrSpatial Parse(JsonElement attributes)
    {
        ValidateTransformType(attributes);
        var dimensions = ReadOptionalDimensions(attributes);
        var transform = ReadOptionalTransform(attributes);
        var bbox = ReadOptionalBbox(attributes);
        var shape = ReadOptionalShape(attributes);
        var registration = ReadRegistration(attributes);

        if (transform is not null && bbox is not null && shape is not null)
        {
            ValidateTransformMatchesBbox(new GeoZarrSpatialCheckInput
            {
                Transform = transform,
                Shape = shape,
                Bbox = bbox,
                Registration = registration,
            });
        }

        return new ParsedGeoZarrSpatial
        {
            Dimensions = dimensions,
            AffineTransform = transform,
            Bbox = bbox,
            Shape = shape,
            Registration = registration,
        };
    }

    public static GeoZarrDerivedExtent DeriveExtent(double[] transform, int[] shape, string registration)
    {
        var height = shape[0];
        var width = shape[1];
        var a = transform[0];
        var c = transform[2];
        var e = transform[4];
        var f = transform[5];

        var isNode = string.Equals(registration, "node", StringComparison.Ordinal);
        var halfX = isNode ? a * 0.5 : 0.0;
        var halfY = isNode ? e * 0.5 : 0.0;

        var x0 = c - halfX;
        var x1 = c + (a * width) - halfX;
        var y0 = f - halfY;
        var y1 = f + (e * height) - halfY;

        return new GeoZarrDerivedExtent
        {
            MinX = Math.Min(x0, x1),
            MinY = Math.Min(y0, y1),
            MaxX = Math.Max(x0, x1),
            MaxY = Math.Max(y0, y1),
            YAxisDirection = e > 0 ? GeoZarrYAxisDirection.Ascending : GeoZarrYAxisDirection.Descending,
        };
    }

    public static double[] DeriveNorthUpTransform(double[] bbox, int[] shape)
    {
        var cellWidth = (bbox[2] - bbox[0]) / shape[1];
        var cellHeight = (bbox[3] - bbox[1]) / shape[0];
        return [cellWidth, 0.0, bbox[0], 0.0, -cellHeight, bbox[3]];
    }

    public static void ValidateTransformMatchesBbox(GeoZarrSpatialCheckInput check)
    {
        var derived = DeriveExtent(check.Transform, check.Shape, check.Registration);
        var spanX = Math.Max(check.Bbox[2] - check.Bbox[0], 1.0);
        var spanY = Math.Max(check.Bbox[3] - check.Bbox[1], 1.0);
        var tolX = Math.Max(spanX * BboxRelativeTolerance, BboxAbsoluteTolerance);
        var tolY = Math.Max(spanY * BboxRelativeTolerance, BboxAbsoluteTolerance);

        if (Math.Abs(derived.MinX - check.Bbox[0]) > tolX
            || Math.Abs(derived.MaxX - check.Bbox[2]) > tolX
            || Math.Abs(derived.MinY - check.Bbox[1]) > tolY
            || Math.Abs(derived.MaxY - check.Bbox[3]) > tolY)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.SpatialMismatch,
                "GeoZarr spatial:bbox does not match spatial:transform and spatial:shape.");
        }
    }

    public static (string? XDim, string? YDim) ResolveAxisNames(string[] spatialDimensions)
    {
        if (spatialDimensions.Length != 2)
        {
            return (null, null);
        }

        var first = spatialDimensions[0];
        var second = spatialDimensions[1];
        if (IsExplicitXName(first) && IsExplicitYName(second))
        {
            return (first, second);
        }

        return (second, first);
    }

    public static double[]? ReadOptionalTransform(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("spatial:transform", out var element))
        {
            return null;
        }

        var values = ReadFiniteDoubleArray(element, 6, GeoZarrReasonCodes.InvalidTransform);
        ValidateAffineMatrix(values);
        return values;
    }

    public static double[]? ReadOptionalBbox(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("spatial:bbox", out var element))
        {
            return null;
        }

        var bbox = ReadFiniteDoubleArray(element, 4, GeoZarrReasonCodes.InvalidSpatial);
        if (bbox[2] <= bbox[0] || bbox[3] <= bbox[1])
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidSpatial,
                "GeoZarr spatial:bbox must satisfy xmin < xmax and ymin < ymax.");
        }

        return bbox;
    }

    public static int[]? ReadOptionalShape(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("spatial:shape", out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 2)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidSpatial,
                "GeoZarr spatial:shape must be a 2-element array of positive integers.");
        }

        var shape = new int[2];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var dim) || dim <= 0)
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidSpatial,
                    "GeoZarr spatial:shape entries must be positive integers.");
            }

            shape[index++] = dim;
        }

        return shape;
    }

    private static void ValidateTransformType(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("spatial:transform_type", out var element))
        {
            return;
        }

        if (element.ValueKind != JsonValueKind.String
            || !string.Equals(element.GetString(), "affine", StringComparison.Ordinal))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTransform,
                "GeoZarr spatial:transform_type only supports 'affine'.");
        }
    }

    private static string[] ReadOptionalDimensions(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("spatial:dimensions", out var element))
        {
            return [];
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 2)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidSpatial,
                "GeoZarr spatial:dimensions must be a 2-element array of dimension names.");
        }

        var dims = new string[2];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidSpatial,
                    "GeoZarr spatial:dimensions entries must be non-empty strings.");
            }

            dims[index++] = item.GetString()!.Trim();
        }

        if (string.Equals(dims[0], dims[1], StringComparison.OrdinalIgnoreCase))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidSpatial,
                "GeoZarr spatial:dimensions must name two distinct axes.");
        }

        return dims;
    }

    private static string ReadRegistration(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("spatial:registration", out var element))
        {
            return "pixel";
        }

        if (element.ValueKind == JsonValueKind.String
            && element.GetString() is ("pixel" or "node") and var value)
        {
            return value;
        }

        throw ZarrSupportMatrix.Reject(
            GeoZarrReasonCodes.InvalidSpatial,
            "GeoZarr spatial:registration must be 'pixel' or 'node'.");
    }

    private static double[] ReadFiniteDoubleArray(JsonElement element, int expectedLength, string reasonCode)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != expectedLength)
        {
            throw ZarrSupportMatrix.Reject(
                reasonCode,
                $"GeoZarr numeric array must contain exactly {expectedLength} finite entries.");
        }

        var values = new double[expectedLength];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number
                || !item.TryGetDouble(out var value)
                || !double.IsFinite(value))
            {
                throw ZarrSupportMatrix.Reject(
                    reasonCode,
                    "GeoZarr numeric array entries must be finite numbers.");
            }

            values[index++] = value;
        }

        return values;
    }

    private static void ValidateAffineMatrix(double[] transform)
    {
        var determinant = (transform[0] * transform[4]) - (transform[1] * transform[3]);
        if (!double.IsFinite(determinant) || Math.Abs(determinant) <= 1e-24)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTransform,
                "GeoZarr spatial:transform must be non-singular.");
        }

        if (Math.Abs(transform[1]) > AxisAlignmentTolerance || Math.Abs(transform[3]) > AxisAlignmentTolerance)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTransform,
                "GeoZarr rotated or sheared spatial:transform matrices are not supported.");
        }

        if (transform[0] <= 0.0 || transform[4] == 0.0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTransform,
                "GeoZarr spatial:transform requires positive X scale and non-zero Y scale.");
        }
    }

    private static bool IsExplicitXName(string name)
        => name.ToLowerInvariant() is "x" or "lon" or "longitude";

    private static bool IsExplicitYName(string name)
        => name.ToLowerInvariant() is "y" or "lat" or "latitude";
}
