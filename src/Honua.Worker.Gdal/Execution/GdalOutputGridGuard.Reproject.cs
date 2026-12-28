// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Shared.Models;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalOutputGridGuard
{
    private const double EarthRadiusMeters = 6_378_137.0;
    private const double DegreesToRadians = Math.PI / 180.0;
    private const double PolarStereographicScaleFactor = 0.97276901289;

    internal sealed record ReprojectGridCheck
    {
        public GdalRasterInput Source { get; init; }

        public string? SourceSrs { get; init; }

        public required string TargetSrs { get; init; }

        public required GdalWorkerOptions Options { get; init; }

        public int ExtraOutputBands { get; init; }
    }

    private sealed class ResolvedReprojectSource
    {
        public GdalRasterDimensionGuard.RasterDimensions Dimensions { get; init; }

        public GeoTiffBounds? Bounds { get; init; }

        public bool IsReferenced { get; init; }

        public bool HasUnparsedGeoreferencing { get; init; }
    }

    private sealed class ProjectedBoundsOutcome
    {
        public GeoTiffBounds? Bounds { get; init; }

        public string? Error { get; init; }

        public static ProjectedBoundsOutcome Unsupported { get; } = new();

        public static ProjectedBoundsOutcome FromBounds(GeoTiffBounds bounds) => new() { Bounds = bounds };

        public static ProjectedBoundsOutcome Failed(string error) => new() { Error = error };
    }

    private sealed class CrsTransformRequest
    {
        public required GeoTiffBounds SourceBounds { get; init; }

        public GdalRasterDimensionGuard.RasterDimensions Dimensions { get; init; }

        public int SourceEpsg { get; init; }

        public int TargetEpsg { get; init; }
    }

    public static GridAdmissionDecision EvaluateReproject(ReprojectGridCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(check.Options);

        var source = ResolveReprojectSource(check.Source);
        if (source is null)
        {
            return check.Source.IsInline
                ? GridAdmissionDecision.Admitted
                : GridAdmissionDecision.NeedsProbe(
                    "referenced raster dimensions and bounds require VRT output-grid verification");
        }

        var bytesPerPixel = ComputeOutputBytesPerPixel(source.Dimensions, check.ExtraOutputBands);
        var baseDecision = EvaluateResolution(GridResolutionRequest.ForPixels(source.Dimensions, bytesPerPixel), check.Options);
        if (!baseDecision.IsAdmitted)
        {
            return baseDecision;
        }

        if (source.IsReferenced)
        {
            return GridAdmissionDecision.NeedsProbe(
                "referenced raster bounds cannot be verified analytically; VRT output-grid probe required");
        }

        if (source.Bounds is null)
        {
            return source.HasUnparsedGeoreferencing
                ? GridAdmissionDecision.NeedsProbe(
                    "georeferenced source bounds could not be derived analytically; VRT output-grid probe required")
                : GridAdmissionDecision.Admitted;
        }

        return EvaluateProjectedBounds(check, source, bytesPerPixel);
    }

    private static GridAdmissionDecision EvaluateProjectedBounds(
        ReprojectGridCheck check,
        ResolvedReprojectSource source,
        long bytesPerPixel)
    {
        var sourceEpsg = NormalizeEpsg(ParseEpsgCode(check.SourceSrs) ?? source.Bounds!.EpsgCode);
        var targetEpsg = NormalizeEpsg(ParseEpsgCode(check.TargetSrs));
        if (sourceEpsg.HasValue && targetEpsg.HasValue && sourceEpsg.Value == targetEpsg.Value)
        {
            return GridAdmissionDecision.Admitted;
        }

        if (!sourceEpsg.HasValue || !targetEpsg.HasValue)
        {
            return GridAdmissionDecision.NeedsProbe(
                "reprojection source or target CRS could not be resolved to an EPSG code; VRT output-grid probe required");
        }

        var projected = TransformBounds(new CrsTransformRequest
        {
            SourceBounds = source.Bounds!,
            Dimensions = source.Dimensions,
            SourceEpsg = sourceEpsg.Value,
            TargetEpsg = targetEpsg.Value,
        });
        if (projected.Error is not null)
        {
            return GridAdmissionDecision.Rejected(projected.Error);
        }

        return projected.Bounds is null
            ? GridAdmissionDecision.NeedsProbe(
                $"reprojection CRS pair EPSG:{sourceEpsg.Value.ToString(CultureInfo.InvariantCulture)} -> EPSG:{targetEpsg.Value.ToString(CultureInfo.InvariantCulture)} cannot be analytically bounded; VRT output-grid probe required")
            : EvaluateResolution(GridResolutionRequest.FromBounds(projected.Bounds, bytesPerPixel), check.Options);
    }

    private static ResolvedReprojectSource? ResolveReprojectSource(GdalRasterInput source)
    {
        if (source.InlineBytes is { } inlineBytes)
        {
            if (!GdalRasterDimensionGuard.TryReadRasterDimensions(inlineBytes, out var dims))
            {
                return null;
            }

            var bounds = GdalGeoTiffBoundsReader.ReadBounds(inlineBytes, dims);
            return new ResolvedReprojectSource
            {
                Dimensions = dims,
                Bounds = bounds,
                HasUnparsedGeoreferencing = bounds is null && GdalGeoTiffBoundsReader.HasGeoreferencingTags(inlineBytes),
            };
        }

        if (source.DeclaredDimensions is not { } declared)
        {
            return null;
        }

        return new ResolvedReprojectSource
        {
            Dimensions = new GdalRasterDimensionGuard.RasterDimensions(
                declared.Width,
                declared.Height,
                declared.BandCount,
                declared.BitsPerSample),
            IsReferenced = true,
        };
    }

    private static ProjectedBoundsOutcome TransformBounds(CrsTransformRequest request)
    {
        if (SpatialReferenceExtensions.IsWebMercatorSrid(request.TargetEpsg)
            && GeographicSridClassifier.IsGeographicSrid(request.SourceEpsg))
        {
            return TransformGeographicToWebMercator(request);
        }

        if (SpatialReferenceExtensions.IsWebMercatorSrid(request.TargetEpsg)
            && IsPolarStereographicEpsg(request.SourceEpsg))
        {
            return TransformPolarToWebMercator(request);
        }

        if (GeographicSridClassifier.IsGeographicSrid(request.TargetEpsg)
            && SpatialReferenceExtensions.IsWebMercatorSrid(request.SourceEpsg))
        {
            return TransformWebMercatorToGeographic(request);
        }

        return ProjectedBoundsOutcome.Unsupported;
    }

    private static ProjectedBoundsOutcome TransformGeographicToWebMercator(CrsTransformRequest request)
    {
        var bounds = request.SourceBounds;
        // Exact poles are unbounded in Web Mercator and cannot be assumed clipped
        // without constraining gdalwarp; require a VRT output-grid probe instead.
        if (bounds.MinY <= -90d || bounds.MaxY >= 90d)
        {
            return ProjectedBoundsOutcome.Unsupported;
        }

        var minX = MercatorX(bounds.MinX);
        var maxX = MercatorX(bounds.MaxX);
        var minY = MercatorY(bounds.MinY);
        var maxY = MercatorY(bounds.MaxY);
        var cellSize = SuggestedDiagonalCellSize(maxX - minX, maxY - minY, request.Dimensions);
        return ProjectedBoundsOutcome.FromBounds(new GeoTiffBounds
        {
            MinX = Math.Min(minX, maxX),
            MinY = Math.Min(minY, maxY),
            MaxX = Math.Max(minX, maxX),
            MaxY = Math.Max(minY, maxY),
            ScaleX = cellSize,
            ScaleY = cellSize,
            EpsgCode = request.TargetEpsg,
        });
    }

    private static ProjectedBoundsOutcome TransformPolarToWebMercator(CrsTransformRequest request)
    {
        var bounds = request.SourceBounds;
        var minRadius = double.Hypot(Math.Clamp(0d, bounds.MinX, bounds.MaxX), Math.Clamp(0d, bounds.MinY, bounds.MaxY));
        if (minRadius <= 1e-6)
        {
            return ProjectedBoundsOutcome.Failed(
                "derived output grid for polar-to-WebMercator reprojection is unbounded when source extent covers a pole");
        }

        var maxRadius = MaxCornerRadius(bounds);
        var maxAbsLat = PolarRadiusToLatitude(minRadius);
        var minAbsLat = PolarRadiusToLatitude(maxRadius);
        if (maxAbsLat >= 90d)
        {
            return ProjectedBoundsOutcome.Failed(
                "derived output grid for polar-to-WebMercator reprojection is unbounded near a pole");
        }

        var minY = MercatorY(minAbsLat);
        var maxY = MercatorY(maxAbsLat);
        var cornerCellSize = PolarCornerDiagonalCellSize(bounds, request.Dimensions);
        var extentX = Math.Min(2d * Math.PI * EarthRadiusMeters, Math.Max(bounds.MaxX - bounds.MinX, bounds.MaxY - bounds.MinY));
        return ProjectedBoundsOutcome.FromBounds(new GeoTiffBounds
        {
            MinX = -extentX / 2d,
            MinY = minY,
            MaxX = extentX / 2d,
            MaxY = maxY,
            ScaleX = cornerCellSize,
            ScaleY = cornerCellSize,
            EpsgCode = request.TargetEpsg,
        });
    }

    private static ProjectedBoundsOutcome TransformWebMercatorToGeographic(CrsTransformRequest request)
    {
        var bounds = request.SourceBounds;
        var minX = InverseMercatorX(bounds.MinX);
        var maxX = InverseMercatorX(bounds.MaxX);
        var minY = InverseMercatorY(bounds.MinY);
        var maxY = InverseMercatorY(bounds.MaxY);
        var cellSize = SuggestedDiagonalCellSize(maxX - minX, maxY - minY, request.Dimensions);
        return ProjectedBoundsOutcome.FromBounds(new GeoTiffBounds
        {
            MinX = Math.Min(minX, maxX),
            MinY = Math.Min(minY, maxY),
            MaxX = Math.Max(minX, maxX),
            MaxY = Math.Max(minY, maxY),
            ScaleX = cellSize,
            ScaleY = cellSize,
            EpsgCode = request.TargetEpsg,
        });
    }

    // Mirrors GDAL's GDALSuggestedWarpOutput2 diagonal-preserving pixel size.
    private static double SuggestedDiagonalCellSize(
        double extentX,
        double extentY,
        GdalRasterDimensionGuard.RasterDimensions dims)
    {
        var sourceDiagonal = double.Hypot(dims.Width, dims.Height);
        var targetDiagonal = double.Hypot(Math.Abs(extentX), Math.Abs(extentY));
        return sourceDiagonal > 0d && targetDiagonal > 0d ? targetDiagonal / sourceDiagonal : 1d;
    }

    private static double PolarCornerDiagonalCellSize(
        GeoTiffBounds bounds,
        GdalRasterDimensionGuard.RasterDimensions dims)
    {
        var c0 = ProjectPolarPointToWebMercator(bounds.MinX, bounds.MinY);
        var c1 = ProjectPolarPointToWebMercator(bounds.MaxX, bounds.MinY);
        var c2 = ProjectPolarPointToWebMercator(bounds.MinX, bounds.MaxY);
        var c3 = ProjectPolarPointToWebMercator(bounds.MaxX, bounds.MaxY);
        var diag1 = double.Hypot(c3.X - c0.X, c3.Y - c0.Y);
        var diag2 = double.Hypot(c2.X - c1.X, c2.Y - c1.Y);
        var sourceDiagonal = double.Hypot(dims.Width, dims.Height);
        var minDiagonal = Math.Min(diag1, diag2);
        return sourceDiagonal > 0d && double.IsFinite(minDiagonal) && minDiagonal > 0d
            ? minDiagonal / sourceDiagonal
            : Math.Min(bounds.ScaleX, bounds.ScaleY);
    }

    private static (double X, double Y) ProjectPolarPointToWebMercator(double x, double y)
    {
        var lonDeg = Math.Atan2(x, -y) / DegreesToRadians;
        var latDeg = PolarRadiusToLatitude(double.Hypot(x, y));
        return (MercatorX(lonDeg), MercatorY(latDeg));
    }

    private static double MaxCornerRadius(GeoTiffBounds bounds)
        => Math.Max(
            Math.Max(double.Hypot(bounds.MinX, bounds.MinY), double.Hypot(bounds.MaxX, bounds.MinY)),
            Math.Max(double.Hypot(bounds.MinX, bounds.MaxY), double.Hypot(bounds.MaxX, bounds.MaxY)));

    private static int? NormalizeEpsg(int? epsg)
        => epsg.HasValue ? SpatialReferenceExtensions.NormalizeWebMercatorSrid(epsg.Value) : null;

    private static int? ParseEpsgCode(string? srs)
    {
        if (string.IsNullOrWhiteSpace(srs))
        {
            return null;
        }

        var trimmed = srs.Trim();
        if (string.Equals(trimmed, "OGC:CRS84", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "CRS84", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "urn:ogc:def:crs:OGC:1.3:CRS84", StringComparison.OrdinalIgnoreCase))
        {
            return 4326;
        }

        const string urnPrefix = "urn:ogc:def:crs:EPSG::";
        if (trimmed.StartsWith(urnPrefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[urnPrefix.Length..];
        }
        else if (trimmed.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[5..];
        }

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && code > 0
            ? code
            : null;
    }

    private static bool IsPolarStereographicEpsg(int epsg)
        => epsg is 3413 or 3031 or 3995 or 3411 or 3412 or 3976 or 5936;

    private static double MercatorX(double lonDegrees)
        => EarthRadiusMeters * lonDegrees * DegreesToRadians;

    private static double MercatorY(double latDegrees)
        => EarthRadiusMeters * Math.Log(Math.Tan((Math.PI / 4.0) + (latDegrees * DegreesToRadians / 2.0)));

    private static double InverseMercatorX(double xMeters)
        => xMeters / (EarthRadiusMeters * DegreesToRadians);

    private static double InverseMercatorY(double yMeters)
        => ((2.0 * Math.Atan(Math.Exp(yMeters / EarthRadiusMeters))) - (Math.PI / 2.0)) / DegreesToRadians;

    private static double PolarRadiusToLatitude(double radiusMeters)
        => Math.Clamp(
            90.0 - (2.0 * Math.Atan(radiusMeters / (2.0 * EarthRadiusMeters * PolarStereographicScaleFactor)) / DegreesToRadians),
            0.0,
            90.0);
}
