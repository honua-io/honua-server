// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalOutputGridGuard
{
    public static bool TryAdmit(long width, long height, GdalWorkerOptions options, out string error)
        => TryAdmitWithFootprint(width, height, bytesPerPixel: 8L, options, out error);

    public static bool TryAdmitWithFootprint(
        long width,
        long height,
        long bytesPerPixel,
        GdalWorkerOptions options,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(options);
        error = "";

        if (width < 1 || height < 1)
        {
            error = "requested output grid width and height must both be positive";
            return false;
        }

        if (bytesPerPixel <= 0)
        {
            error = "estimated output bytes per pixel must be positive";
            return false;
        }

        if (width > options.MaxRasterWidth)
        {
            error = $"requested output grid width {width.ToString(CultureInfo.InvariantCulture)} exceeds configured MaxRasterWidth={options.MaxRasterWidth.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        if (height > options.MaxRasterHeight)
        {
            error = $"requested output grid height {height.ToString(CultureInfo.InvariantCulture)} exceeds configured MaxRasterHeight={options.MaxRasterHeight.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        // width and height are each already bounded by the int-typed MaxRasterWidth /
        // MaxRasterHeight caps above, so the product cannot exceed int.MaxValue² and can
        // never overflow Int64 — no checked-multiply / overflow guard is needed here.
        long pixels = width * height;

        if (pixels > options.MaxRasterPixels)
        {
            error = $"requested output grid pixel count {pixels.ToString(CultureInfo.InvariantCulture)} (width×height) exceeds configured MaxRasterPixels={options.MaxRasterPixels.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        if (pixels > (double)options.MaxDecodedRasterBytes / bytesPerPixel)
        {
            error = $"estimated output grid size {pixels.ToString(CultureInfo.InvariantCulture)} pixels × {bytesPerPixel.ToString(CultureInfo.InvariantCulture)} bytes/pixel exceeds configured MaxDecodedRasterBytes={options.MaxDecodedRasterBytes.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        return true;
    }

    public static bool TryAdmitResolution(
        double extentX,
        double extentY,
        double cellSizeX,
        double cellSizeY,
        GdalWorkerOptions options,
        out string error)
        => TryAdmitResolutionWithFootprint(
            extentX,
            extentY,
            cellSizeX,
            cellSizeY,
            bytesPerPixel: 8,
            options,
            out error);

    public static bool TryAdmitResolutionWithFootprint(
        double extentX,
        double extentY,
        double cellSizeX,
        double cellSizeY,
        long bytesPerPixel,
        GdalWorkerOptions options,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(options);
        error = "";

        if (!IsPositiveFinite(cellSizeX) || !IsPositiveFinite(cellSizeY))
        {
            error = "target cell size must be a positive finite number";
            return false;
        }

        if (bytesPerPixel <= 0)
        {
            error = "estimated output bytes per pixel must be positive";
            return false;
        }

        if (!double.IsFinite(extentX) || !double.IsFinite(extentY))
        {
            error = "input extent must be finite";
            return false;
        }

        // A zero/degenerate finite extent in both axes (single point or empty envelope) has no span to bound.
        // When only one axis is zero (e.g., a horizontal/vertical 1D line), the non-zero axis still spans
        // multiple output pixels and must be checked with the zero axis clamped to 1 pixel.
        if (extentX <= 0d && extentY <= 0d)
        {
            return true;
        }

        // One output pixel per target cell across the extent, rounded up — the grid
        // gdalwarp / gdal_rasterize materialize for -tr.
        double width = extentX <= 0d ? 1d : Math.Ceiling(extentX / cellSizeX);
        double height = extentY <= 0d ? 1d : Math.Ceiling(extentY / cellSizeY);

        if (!double.IsFinite(width) || width > options.MaxRasterWidth)
        {
            error = $"derived output grid width {Format(width)} (input extent {Format(extentX)} ÷ target cell size {Format(cellSizeX)}) exceeds configured MaxRasterWidth={options.MaxRasterWidth.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        if (!double.IsFinite(height) || height > options.MaxRasterHeight)
        {
            error = $"derived output grid height {Format(height)} (input extent {Format(extentY)} ÷ target cell size {Format(cellSizeY)}) exceeds configured MaxRasterHeight={options.MaxRasterHeight.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        // width and height are each already <= the int-typed width/height caps here, so
        // the product is <= int.MaxValue² and is represented exactly by a Double for the
        // comparisons below — no Int64 overflow is possible.
        double pixels = width * height;

        if (pixels > options.MaxRasterPixels)
        {
            error = $"derived output grid pixel count {Format(pixels)} (input extent ÷ target cell size) exceeds configured MaxRasterPixels={options.MaxRasterPixels.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        // Rasterize/grid callers use the single-band Float64 default; resample supplies
        // the source band count and sample width that gdalwarp preserves.
        // Divide in double space (widen the long numerator) rather than truncating
        // integer division first: MaxDecodedRasterBytes is not guaranteed to be a
        // multiple of the output footprint, and a floored integer threshold would reject a
        // pixel count that is actually still within the configured byte budget.
        if (pixels > (double)options.MaxDecodedRasterBytes / bytesPerPixel)
        {
            error = $"estimated output grid size {Format(pixels)} pixels × {bytesPerPixel.ToString(CultureInfo.InvariantCulture)} bytes/pixel exceeds configured MaxDecodedRasterBytes={options.MaxDecodedRasterBytes.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        RasterExecutionRecorder.Current?.ObservePlannedOutput(pixels);
        return true;
    }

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

    internal static bool TryParseGdalInfoCrs(string gdalInfoJson, out bool hasCrs, out int? epsgCode)
    {
        hasCrs = false;
        epsgCode = null;
        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(gdalInfoJson);
            var root = document.RootElement;

            if (root.TryGetProperty("stac", out var stac)
                && stac.ValueKind == JsonValueKind.Object
                && stac.TryGetProperty("proj:epsg", out var stacEpsg)
                && stacEpsg.ValueKind == JsonValueKind.Number
                && stacEpsg.TryGetInt32(out var parsedStacEpsg)
                && parsedStacEpsg > 0)
            {
                hasCrs = true;
                epsgCode = parsedStacEpsg;
            }

            if (root.TryGetProperty("coordinateSystem", out var cs) && cs.ValueKind == JsonValueKind.Object)
            {
                if (cs.TryGetProperty("projjson", out var projjson)
                    && projjson.ValueKind == JsonValueKind.Object
                    && projjson.TryGetProperty("id", out var idElem)
                    && idElem.ValueKind == JsonValueKind.Object
                    && idElem.TryGetProperty("authority", out var authElem)
                    && authElem.ValueKind == JsonValueKind.String
                    && string.Equals(authElem.GetString(), "EPSG", StringComparison.OrdinalIgnoreCase)
                    && idElem.TryGetProperty("code", out var codeElem))
                {
                    hasCrs = true;
                    if (codeElem.ValueKind == JsonValueKind.Number && codeElem.TryGetInt32(out var numCode) && numCode > 0)
                    {
                        epsgCode ??= numCode;
                    }
                    else if (codeElem.ValueKind == JsonValueKind.String
                        && int.TryParse(codeElem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var strCode)
                        && strCode > 0)
                    {
                        epsgCode ??= strCode;
                    }
                }

                if (cs.TryGetProperty("wkt", out var wktElem) && wktElem.ValueKind == JsonValueKind.String)
                {
                    var wkt = wktElem.GetString();
                    if (!string.IsNullOrWhiteSpace(wkt))
                    {
                        hasCrs = true;
                        epsgCode ??= TryParseRootWktEpsg(wkt);
                    }
                }
            }

            return hasCrs;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static int? TryParseRootWktEpsg(string wkt)
    {
        // Locate top-level ID["EPSG",<code>] (WKT2) or AUTHORITY["EPSG","<code>"] (WKT1)
        // at bracket depth 1 so inner GEOGCS/datum/unit authorities are never confused
        // with the root CRS EPSG code.
        var depth = 0;
        var inQuotes = false;
        int? rootEpsg = null;
        for (var i = 0; i < wkt.Length; i++)
        {
            var c = wkt[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (inQuotes)
            {
                continue;
            }

            if (c == '[')
            {
                if (depth == 1)
                {
                    var tokenStart = i - 1;
                    while (tokenStart >= 0 && (char.IsAsciiLetter(wkt[tokenStart]) || wkt[tokenStart] == '_'))
                    {
                        tokenStart--;
                    }

                    var keyword = wkt.AsSpan(tokenStart + 1, i - tokenStart - 1);
                    if (keyword.Equals("ID", StringComparison.OrdinalIgnoreCase)
                        || keyword.Equals("AUTHORITY", StringComparison.OrdinalIgnoreCase))
                    {
                        var closeBracket = wkt.IndexOf(']', i + 1);
                        if (closeBracket > i + 1
                            && TryParseWktEpsgBody(wkt.AsSpan(i + 1, closeBracket - i - 1), out var parsed))
                        {
                            rootEpsg = parsed;
                        }
                    }
                }

                depth++;
            }
            else if (c == ']')
            {
                depth = Math.Max(0, depth - 1);
            }
        }

        return rootEpsg;
    }

    private static bool TryParseWktEpsgBody(ReadOnlySpan<char> body, out int epsg)
    {
        epsg = 0;
        var comma = body.IndexOf(',');
        if (comma <= 0 || comma >= body.Length - 1)
        {
            return false;
        }

        var authority = body[..comma].Trim().Trim('"');
        if (!authority.Equals("EPSG", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = body[(comma + 1)..];
        var nextComma = rest.IndexOf(',');
        var codeSpan = (nextComma >= 0 ? rest[..nextComma] : rest).Trim().Trim('"');
        return int.TryParse(codeSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out epsg) && epsg > 0;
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

    internal static bool TryParseGdalInfoPixelScale(string gdalInfoJson, out double scaleX, out double scaleY)
    {
        scaleX = 0d;
        scaleY = 0d;
        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(gdalInfoJson);
            if (!document.RootElement.TryGetProperty("geoTransform", out var gt)
                || gt.ValueKind != System.Text.Json.JsonValueKind.Array
                || gt.GetArrayLength() < 6)
            {
                return false;
            }

            var gx = gt[1].GetDouble();
            var rx = gt[2].GetDouble();
            var ry = gt[4].GetDouble();
            var gy = gt[5].GetDouble();
            var sx = Math.Sqrt(gx * gx + ry * ry);
            var sy = Math.Sqrt(rx * rx + gy * gy);
            if (!IsPositiveFinite(sx) || !IsPositiveFinite(sy))
            {
                return false;
            }

            scaleX = sx;
            scaleY = sy;
            return true;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static long EstimateBytesPerPixelWithAlpha(int bandCount, int bitsPerSample)
    {
        var bytesPerSample = Math.Max(1L, (bitsPerSample + 7L) / 8L);
        var bands = Math.Max(1L, bandCount) + 1L; // +1 for -dstalpha
        return bands * bytesPerSample;
    }

    private const double EarthRadiusMeters = 6_378_137.0;
    private const double DegreesToRadians = Math.PI / 180.0;
    private const double PolarStereographicScaleFactor = 0.97276901289;

    internal sealed class GridAdmissionDecision
    {
        public bool IsAdmitted { get; init; }

        public bool RequiresProbe { get; init; }

        public string Error { get; init; } = "";

        public static GridAdmissionDecision Admitted { get; } = new() { IsAdmitted = true };

        public static GridAdmissionDecision Rejected(string error) => new() { IsAdmitted = false, Error = error };

        public static GridAdmissionDecision NeedsProbe(string reason) => new()
        {
            IsAdmitted = false,
            RequiresProbe = true,
            Error = reason,
        };
    }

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

    private sealed class GridResolutionRequest
    {
        public double ExtentX { get; init; }

        public double ExtentY { get; init; }

        public double CellSizeX { get; init; }

        public double CellSizeY { get; init; }

        public long BytesPerPixel { get; init; }

        public static GridResolutionRequest ForPixels(
            GdalRasterDimensionGuard.RasterDimensions dims,
            long bytesPerPixel) => new()
            {
                ExtentX = dims.Width,
                ExtentY = dims.Height,
                CellSizeX = 1d,
                CellSizeY = 1d,
                BytesPerPixel = bytesPerPixel,
            };

        public static GridResolutionRequest FromBounds(GeoTiffBounds bounds, long bytesPerPixel) => new()
        {
            ExtentX = bounds.MaxX - bounds.MinX,
            ExtentY = bounds.MaxY - bounds.MinY,
            CellSizeX = bounds.ScaleX,
            CellSizeY = bounds.ScaleY,
            BytesPerPixel = bytesPerPixel,
        };
    }

    private sealed class MosaicGridAccumulator
    {
        private bool _hasBounds;
        private bool _hasScale;
        private bool _hasGeoreferencedWithoutEpsg;
        private bool _requiresProbe;
        private string? _probeReason;
        private int? _targetEpsg;
        private double _unionMinX = double.PositiveInfinity;
        private double _unionMinY = double.PositiveInfinity;
        private double _unionMaxX = double.NegativeInfinity;
        private double _unionMaxY = double.NegativeInfinity;
        private double _maxExtentX;
        private double _maxExtentY;
        private double _minScaleX = double.PositiveInfinity;
        private double _minScaleY = double.PositiveInfinity;

        public long MaxBytesPerPixel { get; private set; }

        public string? RejectionError { get; private set; }

        public void Include(ReadOnlySpan<byte> source)
        {
            if (RejectionError is not null
                || !GdalRasterDimensionGuard.TryReadRasterDimensions(source, out var dims))
            {
                return;
            }

            MaxBytesPerPixel = Math.Max(MaxBytesPerPixel, ComputeBytesPerPixel(dims));
            var bounds = GdalGeoTiffBoundsReader.ReadBounds(source, dims);
            if (bounds is not null)
            {
                IncludeGeoreferencedSource(bounds, dims);
                return;
            }

            if (GdalGeoTiffBoundsReader.HasGeoreferencingTags(source))
            {
                _requiresProbe = true;
                _probeReason ??= "mosaic tile georeferencing could not be derived analytically; VRT output-grid probe required";
            }

            GdalRasterDimensionGuard.ReadGeoTiffPixelScale(source, out var sx, out var sy);
            _hasScale = true;
            _minScaleX = Math.Min(_minScaleX, sx);
            _minScaleY = Math.Min(_minScaleY, sy);
            _maxExtentX = Math.Max(_maxExtentX, dims.Width * sx);
            _maxExtentY = Math.Max(_maxExtentY, dims.Height * sy);
        }

        public GridAdmissionDecision Evaluate(GdalWorkerOptions options)
        {
            if (RejectionError is not null)
            {
                return GridAdmissionDecision.Rejected(RejectionError);
            }

            if (MaxBytesPerPixel <= 0L)
            {
                return GridAdmissionDecision.Admitted;
            }

            GridAdmissionDecision decision;
            if (_hasBounds)
            {
                decision = EvaluateResolution(
                    new GridResolutionRequest
                    {
                        ExtentX = _unionMaxX - _unionMinX,
                        ExtentY = _unionMaxY - _unionMinY,
                        CellSizeX = _minScaleX,
                        CellSizeY = _minScaleY,
                        BytesPerPixel = MaxBytesPerPixel,
                    },
                    options);
            }
            else if (_hasScale)
            {
                decision = EvaluateResolution(
                    new GridResolutionRequest
                    {
                        ExtentX = _maxExtentX,
                        ExtentY = _maxExtentY,
                        CellSizeX = _minScaleX,
                        CellSizeY = _minScaleY,
                        BytesPerPixel = MaxBytesPerPixel,
                    },
                    options);
            }
            else
            {
                decision = GridAdmissionDecision.Admitted;
            }

            if (!decision.IsAdmitted)
            {
                return decision;
            }

            return _requiresProbe
                ? GridAdmissionDecision.NeedsProbe(_probeReason ?? "mosaic output grid requires VRT verification")
                : GridAdmissionDecision.Admitted;
        }

        private void IncludeGeoreferencedSource(
            GeoTiffBounds bounds,
            GdalRasterDimensionGuard.RasterDimensions dims)
        {
            var normalizedSource = NormalizeEpsg(bounds.EpsgCode);
            if (!normalizedSource.HasValue)
            {
                if (_targetEpsg.HasValue)
                {
                    _requiresProbe = true;
                    _probeReason ??= "mosaic combines tiles with and without declared EPSG codes; VRT output-grid probe required";
                }

                _hasGeoreferencedWithoutEpsg = true;
                UnionBounds(bounds);
                return;
            }

            if (!_targetEpsg.HasValue)
            {
                _targetEpsg = normalizedSource;
                if (_hasGeoreferencedWithoutEpsg)
                {
                    _requiresProbe = true;
                    _probeReason ??= "mosaic combines tiles with and without declared EPSG codes; VRT output-grid probe required";
                }

                UnionBounds(bounds);
                return;
            }

            if (normalizedSource.Value == _targetEpsg.Value)
            {
                UnionBounds(bounds);
                return;
            }

            var transformed = TransformBounds(new CrsTransformRequest
            {
                SourceBounds = bounds,
                Dimensions = dims,
                SourceEpsg = normalizedSource.Value,
                TargetEpsg = _targetEpsg.Value,
            });
            if (transformed.Error is not null)
            {
                RejectionError = transformed.Error;
                return;
            }

            if (transformed.Bounds is not null)
            {
                UnionBounds(transformed.Bounds);
                return;
            }

            _requiresProbe = true;
            _probeReason ??= $"mosaic CRS pair EPSG:{normalizedSource.Value.ToString(CultureInfo.InvariantCulture)} -> EPSG:{_targetEpsg.Value.ToString(CultureInfo.InvariantCulture)} cannot be analytically bounded; VRT output-grid probe required";
        }

        private void UnionBounds(GeoTiffBounds bounds)
        {
            _hasBounds = true;
            _unionMinX = Math.Min(_unionMinX, bounds.MinX);
            _unionMinY = Math.Min(_unionMinY, bounds.MinY);
            _unionMaxX = Math.Max(_unionMaxX, bounds.MaxX);
            _unionMaxY = Math.Max(_unionMaxY, bounds.MaxY);
            _minScaleX = Math.Min(_minScaleX, bounds.ScaleX);
            _minScaleY = Math.Min(_minScaleY, bounds.ScaleY);
        }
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

    public static GridAdmissionDecision EvaluateMosaic(
        IReadOnlyList<byte[]> sources,
        GdalWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(options);

        var accumulator = new MosaicGridAccumulator();
        for (var i = 0; i < sources.Count; i++)
        {
            accumulator.Include(sources[i]);
        }

        return accumulator.Evaluate(options);
    }

    private static GridAdmissionDecision EvaluateResolution(
        GridResolutionRequest request,
        GdalWorkerOptions options)
        => TryAdmitResolutionWithFootprint(
            request.ExtentX,
            request.ExtentY,
            request.CellSizeX,
            request.CellSizeY,
            request.BytesPerPixel,
            options,
            out var error)
            ? GridAdmissionDecision.Admitted
            : GridAdmissionDecision.Rejected(error);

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

    private static long ComputeBytesPerPixel(GdalRasterDimensionGuard.RasterDimensions dims)
        => dims.Bands > 0 && dims.BitsPerSample > 0
            ? checked((long)dims.Bands * ((dims.BitsPerSample + 7L) / 8L))
            : 8L;

    private static long ComputeOutputBytesPerPixel(GdalRasterDimensionGuard.RasterDimensions dims, int extraBands)
    {
        var bytesPerSample = dims.BitsPerSample > 0 ? (dims.BitsPerSample + 7L) / 8L : 8L;
        return ComputeBytesPerPixel(dims) + checked((long)Math.Max(0, extraBands) * bytesPerSample);
    }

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

    private static bool IsPositiveFinite(double value) => double.IsFinite(value) && value > 0d;

    private static string Format(double value) => value.ToString("F0", CultureInfo.InvariantCulture);
}
