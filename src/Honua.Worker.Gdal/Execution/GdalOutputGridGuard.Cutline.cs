// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalOutputGridGuard
{
    internal sealed class CutlineGridCheck
    {
        public GdalRasterInput Source { get; init; }

        public required Envelope CutlineEnvelope { get; init; }

        public int? CutlineEpsg { get; init; }

        public string? CutlineCrsName { get; init; }

        public string? GdalInfoJson { get; init; }

        public required GdalWorkerOptions Options { get; init; }

        public int ExtraOutputBands { get; init; }
    }

    internal static GridAdmissionDecision EvaluateCutlineExtent(CutlineGridCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(check.CutlineEnvelope);
        ArgumentNullException.ThrowIfNull(check.Options);

        ResolveCutlineSourceMetadata(
            check.Source,
            check.GdalInfoJson,
            out var scaleX,
            out var scaleY,
            out var bytesPerPixel,
            out var rasterHasCrs,
            out var rasterEpsg);

        if (!check.Source.IsInline && string.IsNullOrWhiteSpace(check.GdalInfoJson))
        {
            return GridAdmissionDecision.NeedsProbe(
                "referenced raster CRS requires output-grid verification before clip materialization");
        }

        var cutlineHasUnrecognizedCrs = !check.CutlineEpsg.HasValue
            && !string.IsNullOrWhiteSpace(check.CutlineCrsName)
            && ParseEpsgCode(check.CutlineCrsName) is null;
        // GeoJSON without an explicit CRS defaults to RFC 7946 WGS 84 (EPSG:4326) in GDAL.
        var cutlineEpsg = NormalizeEpsg(check.CutlineEpsg ?? ParseEpsgCode(check.CutlineCrsName) ?? 4326);
        var normalizedRasterEpsg = NormalizeEpsg(rasterEpsg);

        double extentX;
        double extentY;
        if (!rasterHasCrs)
        {
            if (!IsPositiveFinite(scaleX) || !IsPositiveFinite(scaleY))
            {
                return check.Source.IsInline
                    ? GridAdmissionDecision.Admitted
                    : GridAdmissionDecision.NeedsProbe(
                        "referenced raster pixel scale could not be determined; VRT output-grid probe required");
            }

            extentX = check.CutlineEnvelope.Width;
            extentY = check.CutlineEnvelope.Height;
        }
        else if (!cutlineHasUnrecognizedCrs
            && normalizedRasterEpsg.HasValue
            && cutlineEpsg.HasValue
            && normalizedRasterEpsg.Value == cutlineEpsg.Value)
        {
            if (!IsPositiveFinite(scaleX) || !IsPositiveFinite(scaleY))
            {
                return GridAdmissionDecision.NeedsProbe(
                    "raster pixel scale could not be determined; VRT output-grid probe required");
            }

            extentX = check.CutlineEnvelope.Width;
            extentY = check.CutlineEnvelope.Height;
        }
        else
        {
            if (cutlineHasUnrecognizedCrs || !normalizedRasterEpsg.HasValue || !cutlineEpsg.HasValue)
            {
                return GridAdmissionDecision.NeedsProbe(
                    "cutline and raster CRSs differ and cannot be analytically aligned; VRT output-grid probe required");
            }

            var transformed = TransformEnvelopeExtent(
                check.CutlineEnvelope,
                cutlineEpsg.Value,
                normalizedRasterEpsg.Value);
            if (transformed.Error is not null)
            {
                return GridAdmissionDecision.Rejected(transformed.Error);
            }

            if (!transformed.HasExtent)
            {
                return GridAdmissionDecision.NeedsProbe(
                    $"cutline CRS EPSG:{cutlineEpsg.Value.ToString(CultureInfo.InvariantCulture)} differs from raster CRS EPSG:{normalizedRasterEpsg.Value.ToString(CultureInfo.InvariantCulture)} and cannot be analytically bounded; VRT output-grid probe required");
            }

            if (!IsPositiveFinite(scaleX) || !IsPositiveFinite(scaleY))
            {
                return GridAdmissionDecision.NeedsProbe(
                    "raster pixel scale could not be determined; VRT output-grid probe required");
            }

            extentX = transformed.ExtentX;
            extentY = transformed.ExtentY;
        }

        return TryAdmitResolutionWithFootprint(
            extentX,
            extentY,
            scaleX,
            scaleY,
            bytesPerPixel,
            check.Options,
            out var error)
            ? GridAdmissionDecision.Admitted
            : GridAdmissionDecision.Rejected(error);
    }

    private static void ResolveCutlineSourceMetadata(
        GdalRasterInput sourceInput,
        string? gdalInfoJson,
        out double scaleX,
        out double scaleY,
        out long bytesPerPixel,
        out bool rasterHasCrs,
        out int? rasterEpsg)
    {
        scaleX = 0d;
        scaleY = 0d;
        bytesPerPixel = 8L;
        rasterHasCrs = false;
        rasterEpsg = null;

        if (sourceInput.InlineBytes is { } inlineBytes)
        {
            if (GdalRasterDimensionGuard.TryReadRasterDimensions(inlineBytes, out var dims))
            {
                bytesPerPixel = EstimateBytesPerPixelWithAlpha(dims.Bands, dims.BitsPerSample);
                var bounds = GdalGeoTiffBoundsReader.ReadBounds(inlineBytes, dims);
                if (bounds is not null)
                {
                    scaleX = bounds.ScaleX;
                    scaleY = bounds.ScaleY;
                    rasterEpsg = bounds.EpsgCode;
                    rasterHasCrs = bounds.EpsgCode.HasValue;
                }
                else
                {
                    GdalRasterDimensionGuard.ReadGeoTiffPixelScale(inlineBytes, out scaleX, out scaleY);
                    rasterEpsg = GdalGeoTiffBoundsReader.ReadEpsgCode(inlineBytes);
                    rasterHasCrs = rasterEpsg.HasValue;
                }
            }
        }
        else if (sourceInput.DeclaredDimensions is { } declared)
        {
            bytesPerPixel = EstimateBytesPerPixelWithAlpha(declared.BandCount, declared.BitsPerSample);
            if (sourceInput.DeclaredPixelScale is { } declaredScale)
            {
                scaleX = declaredScale.X;
                scaleY = declaredScale.Y;
            }
        }

        if (!string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            if ((!IsPositiveFinite(scaleX) || !IsPositiveFinite(scaleY))
                && TryParseGdalInfoPixelScale(gdalInfoJson, out var infoScaleX, out var infoScaleY))
            {
                scaleX = infoScaleX;
                scaleY = infoScaleY;
            }

            if (TryParseGdalInfoCrs(gdalInfoJson, out var infoHasCrs, out var infoEpsg))
            {
                rasterHasCrs |= infoHasCrs;
                rasterEpsg ??= infoEpsg;
            }
        }
    }

    private readonly record struct EnvelopeExtentOutcome(bool HasExtent, double ExtentX, double ExtentY, string? Error)
    {
        public static EnvelopeExtentOutcome Unsupported => new(false, 0d, 0d, null);

        public static EnvelopeExtentOutcome FromExtent(double extentX, double extentY) => new(true, extentX, extentY, null);

        public static EnvelopeExtentOutcome Failed(string error) => new(false, 0d, 0d, error);
    }

    private static EnvelopeExtentOutcome TransformEnvelopeExtent(Envelope envelope, int sourceEpsg, int targetEpsg)
    {
        if (!double.IsFinite(envelope.MinX) || !double.IsFinite(envelope.MaxX)
            || !double.IsFinite(envelope.MinY) || !double.IsFinite(envelope.MaxY))
        {
            return EnvelopeExtentOutcome.Failed("cutline envelope coordinates must be finite");
        }

        if (SpatialReferenceExtensions.IsWebMercatorSrid(targetEpsg)
            && GeographicSridClassifier.IsGeographicSrid(sourceEpsg))
        {
            if (envelope.MinY <= -90d || envelope.MaxY >= 90d)
            {
                return EnvelopeExtentOutcome.Failed(
                    "derived output grid for geographic-to-WebMercator cutline clip is unbounded at latitude +/-90 degrees");
            }

            var minX = MercatorX(envelope.MinX);
            var maxX = MercatorX(envelope.MaxX);
            var minY = MercatorY(envelope.MinY);
            var maxY = MercatorY(envelope.MaxY);
            return EnvelopeExtentOutcome.FromExtent(Math.Abs(maxX - minX), Math.Abs(maxY - minY));
        }

        if (GeographicSridClassifier.IsGeographicSrid(targetEpsg)
            && SpatialReferenceExtensions.IsWebMercatorSrid(sourceEpsg))
        {
            var minX = InverseMercatorX(envelope.MinX);
            var maxX = InverseMercatorX(envelope.MaxX);
            var minY = InverseMercatorY(envelope.MinY);
            var maxY = InverseMercatorY(envelope.MaxY);
            return EnvelopeExtentOutcome.FromExtent(Math.Abs(maxX - minX), Math.Abs(maxY - minY));
        }

        if (SpatialReferenceExtensions.IsWebMercatorSrid(targetEpsg)
            && IsPolarStereographicEpsg(sourceEpsg))
        {
            var minRadius = double.Hypot(
                Math.Clamp(0d, envelope.MinX, envelope.MaxX),
                Math.Clamp(0d, envelope.MinY, envelope.MaxY));
            if (minRadius <= 1e-6)
            {
                return EnvelopeExtentOutcome.Failed(
                    "derived output grid for polar-to-WebMercator cutline clip is unbounded when cutline covers a pole");
            }

            var maxRadius = Math.Max(
                Math.Max(double.Hypot(envelope.MinX, envelope.MinY), double.Hypot(envelope.MaxX, envelope.MinY)),
                Math.Max(double.Hypot(envelope.MinX, envelope.MaxY), double.Hypot(envelope.MaxX, envelope.MaxY)));
            var maxAbsLat = PolarRadiusToLatitude(minRadius);
            var minAbsLat = PolarRadiusToLatitude(maxRadius);
            if (maxAbsLat >= 90d)
            {
                return EnvelopeExtentOutcome.Failed(
                    "derived output grid for polar-to-WebMercator cutline clip is unbounded near a pole");
            }

            var extentX = Math.Min(
                2d * Math.PI * EarthRadiusMeters,
                Math.Max(envelope.MaxX - envelope.MinX, envelope.MaxY - envelope.MinY));
            var extentY = Math.Abs(MercatorY(maxAbsLat) - MercatorY(minAbsLat));
            return EnvelopeExtentOutcome.FromExtent(extentX, extentY);
        }

        return EnvelopeExtentOutcome.Unsupported;
    }

    private static long EstimateBytesPerPixelWithAlpha(int bandCount, int bitsPerSample)
    {
        var bytesPerSample = Math.Max(1L, (bitsPerSample + 7L) / 8L);
        var bands = Math.Max(1L, bandCount) + 1L; // +1 for -dstalpha
        return bands * bytesPerSample;
    }
}
