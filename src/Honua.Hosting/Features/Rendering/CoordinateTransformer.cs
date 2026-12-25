// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;

namespace Honua.Infrastructure.Rendering;

internal static class CoordinateTransformer
{
    private const double EarthRadius = SpatialConstants.EarthRadius;
    private const double GeographicWorldWidth = 360.0;
    private const int ExtentSampleSegmentsPerEdge = 4;
    private static readonly double WebMercatorWorldHalfWidth = Math.PI * EarthRadius;
    private static readonly double WebMercatorWorldWidth = WebMercatorWorldHalfWidth * 2.0;

    internal static bool CanTransformInMemory(int fromSrid, int toSrid)
        => fromSrid == toSrid ||
           ((IsWgs84Srid(fromSrid) || IsWebMercatorSrid(fromSrid)) && (IsWgs84Srid(toSrid) || IsWebMercatorSrid(toSrid)));

    public static SkiaMapRenderer.RenderExtent TransformExtent(
        SkiaMapRenderer.RenderExtent extent,
        int fromSrid,
        int toSrid)
    {
        if (fromSrid == toSrid ||
            (IsWebMercatorSrid(fromSrid) && IsWebMercatorSrid(toSrid)))
        {
            return extent;
        }

        // geographic -> web mercator
        if (IsWgs84Srid(fromSrid) && IsWebMercatorSrid(toSrid))
        {
            return TransformSampledExtent(extent, LonLatToWebMercator);
        }

        // web mercator -> geographic
        if (IsWebMercatorSrid(fromSrid) && IsWgs84Srid(toSrid))
        {
            return TransformSampledExtent(extent, WebMercatorToLonLat);
        }

        throw new NotSupportedException(
            $"In-memory coordinate transform from SRID {fromSrid} to {toSrid} is not supported.");
    }

    public static global::Honua.Infrastructure.Rendering.RenderExtent TransformExtent(
        global::Honua.Infrastructure.Rendering.RenderExtent extent,
        int fromSrid,
        int toSrid)
    {
        var transformed = TransformExtent(ToRendererExtent(extent), fromSrid, toSrid);
        return ToSharedExtent(transformed);
    }

    public static (double X, double Y) TransformPoint(double x, double y, int fromSrid, int toSrid)
    {
        if (fromSrid == toSrid ||
            (IsWebMercatorSrid(fromSrid) && IsWebMercatorSrid(toSrid)))
        {
            return (x, y);
        }

        if (IsWgs84Srid(fromSrid) && IsWebMercatorSrid(toSrid))
        {
            return LonLatToWebMercator(x, y);
        }

        if (IsWebMercatorSrid(fromSrid) && IsWgs84Srid(toSrid))
        {
            return WebMercatorToLonLat(x, y);
        }

        throw new NotSupportedException(
            $"In-memory coordinate transform from SRID {fromSrid} to {toSrid} is not supported.");
    }

    private static bool IsWebMercatorSrid(int srid)
        => SpatialReferenceExtensions.IsWebMercatorSrid(srid);

    private static bool IsWgs84Srid(int srid)
        => srid == 4326;

    internal static bool IsWrappedGeographicExtent(SkiaMapRenderer.RenderExtent extent)
    {
        return extent.MinX > extent.MaxX &&
            extent.MinX >= -180.0 && extent.MinX <= 180.0 &&
            extent.MaxX >= -180.0 && extent.MaxX <= 180.0 &&
            extent.MinY >= -90.0 && extent.MinY <= 90.0 &&
            extent.MaxY >= -90.0 && extent.MaxY <= 90.0;
    }

    internal static bool IsWrappedWebMercatorExtent(SkiaMapRenderer.RenderExtent extent)
    {
        return extent.MinX > extent.MaxX &&
            extent.MinX >= -WebMercatorWorldHalfWidth && extent.MinX <= WebMercatorWorldHalfWidth &&
            extent.MaxX >= -WebMercatorWorldHalfWidth && extent.MaxX <= WebMercatorWorldHalfWidth &&
            extent.MinY >= -WebMercatorWorldHalfWidth && extent.MinY <= WebMercatorWorldHalfWidth &&
            extent.MaxY >= -WebMercatorWorldHalfWidth && extent.MaxY <= WebMercatorWorldHalfWidth;
    }

    internal static bool TryGetWrappedWorldWidth(SkiaMapRenderer.RenderExtent extent, out double worldWidth)
    {
        if (IsWrappedGeographicExtent(extent))
        {
            worldWidth = GeographicWorldWidth;
            return true;
        }

        if (IsWrappedWebMercatorExtent(extent))
        {
            worldWidth = WebMercatorWorldWidth;
            return true;
        }

        worldWidth = 0;
        return false;
    }

    internal static double GetEffectiveWidth(SkiaMapRenderer.RenderExtent extent)
    {
        if (!TryGetWrappedWorldWidth(extent, out var worldWidth))
        {
            return extent.Width;
        }

        return worldWidth - extent.MinX + extent.MaxX;
    }

    internal static double NormalizeLongitude(double longitude, SkiaMapRenderer.RenderExtent extent)
    {
        if (!TryGetWrappedWorldWidth(extent, out var worldWidth))
        {
            return longitude;
        }

        var normalized = longitude;
        if (normalized < extent.MinX)
        {
            var wraps = Math.Ceiling((extent.MinX - normalized) / worldWidth);
            normalized += wraps * worldWidth;
        }

        return normalized;
    }

    // Defer to the shared SRID classifier so scale math stays aligned with the
    // rest of the server and geocentric CRS codes such as EPSG:4978 are not
    // misclassified as lat/lon.
    private static bool IsGeographicSrid(int srid)
        => SpatialReference.Create(srid).IsGeographic;

    private static SkiaMapRenderer.RenderExtent TransformSampledExtent(
        SkiaMapRenderer.RenderExtent extent,
        Func<double, double, (double X, double Y)> transform)
    {
        var wrapped = TryGetWrappedWorldWidth(extent, out _);
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;

        foreach (var (x, y) in EnumerateSampledExtentPoints(extent))
        {
            var (tx, ty) = transform(x, y);
            minY = Math.Min(minY, ty);
            maxY = Math.Max(maxY, ty);
            if (!wrapped)
            {
                minX = Math.Min(minX, tx);
                maxX = Math.Max(maxX, tx);
            }
        }

        if (wrapped)
        {
            var (wrappedMinX, _) = transform(extent.MinX, extent.MinY);
            var (wrappedMaxX, _) = transform(extent.MaxX, extent.MinY);
            minX = wrappedMinX;
            maxX = wrappedMaxX;
        }

        return new SkiaMapRenderer.RenderExtent(minX, minY, maxX, maxY);
    }

    private static IEnumerable<(double X, double Y)> EnumerateSampledExtentPoints(SkiaMapRenderer.RenderExtent extent)
    {
        if (TryGetWrappedWorldBounds(extent, out var worldMinX, out var worldMaxX))
        {
            foreach (var point in EnumerateSampledExtentPointsForRange(extent.MinX, worldMaxX, extent.MinY, extent.MaxY))
            {
                yield return point;
            }

            foreach (var point in EnumerateSampledExtentPointsForRange(worldMinX, extent.MaxX, extent.MinY, extent.MaxY))
            {
                yield return point;
            }

            yield break;
        }

        foreach (var point in EnumerateSampledExtentPointsForRange(extent.MinX, extent.MaxX, extent.MinY, extent.MaxY))
        {
            yield return point;
        }
    }

    private static bool TryGetWrappedWorldBounds(SkiaMapRenderer.RenderExtent extent, out double worldMinX, out double worldMaxX)
    {
        if (IsWrappedGeographicExtent(extent))
        {
            worldMinX = -180.0;
            worldMaxX = 180.0;
            return true;
        }

        if (IsWrappedWebMercatorExtent(extent))
        {
            worldMinX = -WebMercatorWorldHalfWidth;
            worldMaxX = WebMercatorWorldHalfWidth;
            return true;
        }

        worldMinX = 0;
        worldMaxX = 0;
        return false;
    }

    private static IEnumerable<(double X, double Y)> EnumerateSampledExtentPointsForRange(
        double minX,
        double maxX,
        double minY,
        double maxY)
    {
        for (var i = 0; i <= ExtentSampleSegmentsPerEdge; i++)
        {
            var t = (double)i / ExtentSampleSegmentsPerEdge;
            var x = minX + ((maxX - minX) * t);
            var y = minY + ((maxY - minY) * t);

            yield return (x, minY);
            yield return (x, maxY);
            yield return (minX, y);
            yield return (maxX, y);
        }

        yield return ((minX + maxX) / 2.0, (minY + maxY) / 2.0);
    }

    public static (double X, double Y) LonLatToWebMercator(double longitude, double latitude)
        => WebMercatorMath.LonLatToWebMercator(longitude, latitude);

    public static (double Lon, double Lat) WebMercatorToLonLat(double x, double y)
        => WebMercatorMath.WebMercatorToLonLat(x, y);

    public static SkiaMapRenderer.RenderExtent AdjustExtentForScale(
        SkiaMapRenderer.RenderExtent extent,
        double scaleDenominator,
        int imageWidth,
        int imageHeight,
        int dpi,
        int srid,
        double? linearUnitFactor = null)
    {
        if (!double.IsFinite(scaleDenominator) || scaleDenominator <= 0
            || !IsFiniteExtent(extent)
            || imageWidth <= 0 || imageHeight <= 0 || dpi <= 0
            || (linearUnitFactor.HasValue && !double.IsFinite(linearUnitFactor.Value)))
        {
            return extent;
        }

        var centerX = TryGetWrappedWorldWidth(extent, out _)
            ? extent.MinX + GetEffectiveWidth(extent) / 2.0
            : (extent.MinX + extent.MaxX) / 2.0;
        var centerY = (extent.MinY + extent.MaxY) / 2.0;

        // Inverse of: scaleDenom = (extentWidthMeters / imageWidth) * (dpi / 0.0254)
        var widthMeters = scaleDenominator * imageWidth * 0.0254 / dpi;
        var heightMeters = scaleDenominator * imageHeight * 0.0254 / dpi;

        double halfWidth, halfHeight;

        if (IsGeographicSrid(srid))
        {
            var radiansPerUnit = linearUnitFactor is > 0 ? linearUnitFactor.Value : Math.PI / 180.0;
            var cosLat = Math.Cos(centerY * Math.PI / 180.0);
            var metersPerUnitX = radiansPerUnit * EarthRadius * Math.Max(cosLat, 1e-10);
            var metersPerUnitY = radiansPerUnit * EarthRadius;
            halfWidth = widthMeters / metersPerUnitX / 2.0;
            halfHeight = heightMeters / metersPerUnitY / 2.0;
        }
        else
        {
            var unitFactor = linearUnitFactor is > 0 ? linearUnitFactor.Value : LinearUnitToMeters(srid);
            halfWidth = widthMeters / unitFactor / 2.0;
            halfHeight = heightMeters / unitFactor / 2.0;
        }

        var adjusted = new SkiaMapRenderer.RenderExtent(
            centerX - halfWidth, centerY - halfHeight,
            centerX + halfWidth, centerY + halfHeight);

        return IsGeographicSrid(srid)
            ? NormalizeGeographicExtent(adjusted)
            : adjusted;
    }

    public static global::Honua.Infrastructure.Rendering.RenderExtent AdjustExtentForScale(
        global::Honua.Infrastructure.Rendering.RenderExtent extent,
        double scaleDenominator,
        int imageWidth,
        int imageHeight,
        int dpi,
        int srid,
        double? linearUnitFactor = null)
    {
        var adjusted = AdjustExtentForScale(
            ToRendererExtent(extent), scaleDenominator, imageWidth, imageHeight, dpi, srid, linearUnitFactor);
        return ToSharedExtent(adjusted);
    }

    public static double CalculateScaleDenominator(
        SkiaMapRenderer.RenderExtent extent,
        int imageWidth,
        int dpi,
        int srid,
        double? linearUnitFactor = null)
    {
        if (imageWidth <= 0 || dpi <= 0)
        {
            return 0;
        }

        double extentWidthMeters;

        // If geographic coordinates, convert width to meters at center latitude.
        if (IsGeographicSrid(srid))
        {
            var centerLat = (extent.MinY + extent.MaxY) / 2.0;
            var radiansPerUnit = linearUnitFactor is > 0 ? linearUnitFactor.Value : Math.PI / 180.0;
            extentWidthMeters = GetEffectiveWidth(extent) * radiansPerUnit * EarthRadius * Math.Cos(centerLat * Math.PI / 180.0);
        }
        else
        {
            // Registry factor when the caller resolved one; otherwise the static SRID table.
            var unitFactor = linearUnitFactor is > 0 ? linearUnitFactor.Value : LinearUnitToMeters(srid);
            extentWidthMeters = GetEffectiveWidth(extent) * unitFactor;
        }

        // pixels per meter at the given DPI (1 inch = 0.0254 meters)
        var pixelsPerMeter = dpi / 0.0254;
        var metersPerPixel = extentWidthMeters / imageWidth;

        return metersPerPixel * pixelsPerMeter;
    }

    public static double CalculateScaleDenominator(
        global::Honua.Infrastructure.Rendering.RenderExtent extent,
        int imageWidth,
        int dpi,
        int srid,
        double? linearUnitFactor = null)
        => CalculateScaleDenominator(ToRendererExtent(extent), imageWidth, dpi, srid, linearUnitFactor);

    public static async ValueTask<double?> TryResolveLinearUnitFactorAsync(
        ICrsRegistry? registry,
        int srid,
        CancellationToken cancellationToken)
    {
        if (registry is null)
        {
            return null;
        }

        var definition = await registry.ResolveBySridAsync(srid, cancellationToken).ConfigureAwait(false);
        if (definition?.LinearUnitFactor is double factor && factor > 0 && double.IsFinite(factor))
        {
            return factor;
        }

        return null;
    }

    public static double PixelToMapUnits(
        int pixelTolerance,
        SkiaMapRenderer.RenderExtent mapExtent,
        int imageWidth)
    {
        if (imageWidth <= 0)
        {
            return 0;
        }

        return pixelTolerance * GetEffectiveWidth(mapExtent) / imageWidth;
    }

    public static double PixelToMapUnits(
        int pixelTolerance,
        global::Honua.Infrastructure.Rendering.RenderExtent mapExtent,
        int imageWidth)
        => PixelToMapUnits(pixelTolerance, ToRendererExtent(mapExtent), imageWidth);

    internal static double LinearUnitToMeters(int srid)
        => Honua.Core.Features.Infrastructure.Crs.CrsLinearUnitFactor.LinearUnitToMeters(srid);

    private static SkiaMapRenderer.RenderExtent ToRendererExtent(
        global::Honua.Infrastructure.Rendering.RenderExtent extent)
        => new(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY);

    private static global::Honua.Infrastructure.Rendering.RenderExtent ToSharedExtent(
        SkiaMapRenderer.RenderExtent extent)
        => new(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY);

    private static bool IsFiniteExtent(SkiaMapRenderer.RenderExtent extent)
        => double.IsFinite(extent.MinX)
           && double.IsFinite(extent.MinY)
           && double.IsFinite(extent.MaxX)
           && double.IsFinite(extent.MaxY);

    private static double NormalizeLongitudeValue(double longitude)
    {
        var wrapped = (longitude + 180.0) % 360.0;
        if (wrapped < 0.0)
        {
            wrapped += 360.0;
        }

        return wrapped - 180.0;
    }

    private static SkiaMapRenderer.RenderExtent NormalizeGeographicExtent(SkiaMapRenderer.RenderExtent extent)
    {
        var minX = extent.MinX;
        var maxX = extent.MaxX;

        if (!double.IsFinite(minX) || !double.IsFinite(maxX) || maxX - minX >= 360.0)
        {
            return new SkiaMapRenderer.RenderExtent(-180.0, extent.MinY, 180.0, extent.MaxY);
        }

        var normalizedMinX = NormalizeLongitudeValue(minX);
        var normalizedMaxX = NormalizeLongitudeValue(maxX);
        if (maxX > minX && normalizedMaxX <= -180.0 && Math.Abs(Math.Abs(maxX % 360.0) - 180.0) < 1e-12)
        {
            normalizedMaxX = 180.0;
        }

        return new SkiaMapRenderer.RenderExtent(normalizedMinX, extent.MinY, normalizedMaxX, extent.MaxY);
    }
}
