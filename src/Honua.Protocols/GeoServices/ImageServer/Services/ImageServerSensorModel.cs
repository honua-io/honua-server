// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

internal static class ImageServerSensorModel
{
    public static double? TryReadOffNadirAngle(RasterSensorMetadata? metadata)
    {
        if (metadata?.ExteriorOrientationJson is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (TryGetDouble(root, "offNadirAngle", out var angle) ||
                TryGetDouble(root, "off_nadir_angle", out angle))
            {
                // Off-nadir angle is unsigned (0 = straight down); normalise sign defensively.
                return Math.Abs(angle);
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // When the full RPC polynomial is absent, image-to-ground falls back to the offset and scale affine terms, and a payload without those terms is not a model.
    public static RpcModel? TryReadRpc(RasterSensorMetadata? metadata)
        => ParseRpc(metadata).Model;

    public static (RpcModel? Model, string? Error) ParseRpc(RasterSensorMetadata? metadata)
    {
        if (metadata?.RpcJson is not { Length: > 0 } json)
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, "RPC metadata must be a JSON object.");
            }

            if (ReadRpcAffineTerms(root) is not { } affine)
            {
                return (null, "RPC metadata is missing valid offset or scale terms.");
            }

            var (coefficients, coeffError) = ReadRpcPolynomialCoefficients(root);
            if (coeffError is not null)
            {
                return (null, coeffError);
            }

            return (BuildRpcModel(affine, coefficients), null);
        }
        catch (JsonException)
        {
            return (null, "RPC metadata is not valid JSON.");
        }
    }

    private static RpcAffineTerms? ReadRpcAffineTerms(JsonElement root)
    {
        if (!TryReadAny(root, out var sampleOffset, "sampleOffset", "sampOff", "samp_off") ||
            !TryReadAny(root, out var lineOffset, "lineOffset", "lineOff", "line_off") ||
            !TryReadAny(root, out var longOffset, "longOffset", "longOff", "long_off") ||
            !TryReadAny(root, out var latOffset, "latOffset", "latOff", "lat_off") ||
            !TryReadAny(root, out var sampleScale, "sampleScale", "sampScale", "samp_scale") ||
            !TryReadAny(root, out var lineScale, "lineScale", "lineScl", "line_scale") ||
            !TryReadAny(root, out var longScale, "longScale", "longScl", "long_scale") ||
            !TryReadAny(root, out var latScale, "latScale", "latScl", "lat_scale"))
        {
            return null;
        }

        if (NumericTolerance.IsEffectivelyZero(sampleScale) ||
            NumericTolerance.IsEffectivelyZero(lineScale) ||
            NumericTolerance.IsEffectivelyZero(longScale) ||
            NumericTolerance.IsEffectivelyZero(latScale))
        {
            return null;
        }

        var heightOffset = TryReadAny(root, out var hOff, "heightOffset", "heightOff", "height_off") ? hOff : 0d;
        var heightScale = TryReadAny(root, out var hScale, "heightScale", "heightScl", "height_scale") &&
            !NumericTolerance.IsEffectivelyZero(hScale)
            ? hScale
            : 1d;

        return new RpcAffineTerms(
            sampleOffset, lineOffset, longOffset, latOffset,
            sampleScale, lineScale, longScale, latScale,
            heightOffset, heightScale);
    }

    private static (RpcPolynomialCoefficients? Coefficients, string? Error) ReadRpcPolynomialCoefficients(JsonElement root)
    {
        var lineNum = ReadCoefficientArray(root, ["lineNumCoeff", "line_num_coeff", "lineNumCoefs", "line_num_coefs"]);
        var lineDen = ReadCoefficientArray(root, ["lineDenCoeff", "line_den_coeff", "lineDenCoefs", "line_den_coefs"]);
        var sampNum = ReadCoefficientArray(root, ["sampNumCoeff", "samp_num_coeff", "sampleNumCoeff", "sample_num_coeff", "sampNumCoefs", "samp_num_coefs"]);
        var sampDen = ReadCoefficientArray(root, ["sampDenCoeff", "samp_den_coeff", "sampleDenCoeff", "sample_den_coeff", "sampDenCoefs", "samp_den_coefs"]);

        if (lineNum.Status == CoefficientReadStatus.Invalid ||
            lineDen.Status == CoefficientReadStatus.Invalid ||
            sampNum.Status == CoefficientReadStatus.Invalid ||
            sampDen.Status == CoefficientReadStatus.Invalid)
        {
            return (null, "RPC metadata contains malformed polynomial coefficient arrays.");
        }

        var presentCount = (lineNum.Status == CoefficientReadStatus.Valid ? 1 : 0)
            + (lineDen.Status == CoefficientReadStatus.Valid ? 1 : 0)
            + (sampNum.Status == CoefficientReadStatus.Valid ? 1 : 0)
            + (sampDen.Status == CoefficientReadStatus.Valid ? 1 : 0);

        if (presentCount is > 0 and < 4)
        {
            return (null, "RPC metadata requires all four polynomial coefficient arrays when any is supplied.");
        }

        return presentCount == 4
            ? (new RpcPolynomialCoefficients(lineNum.Values!, lineDen.Values!, sampNum.Values!, sampDen.Values!), null)
            : (null, null);
    }

    private static RpcModel BuildRpcModel(RpcAffineTerms affine, RpcPolynomialCoefficients? coefficients)
        => new(
            SampleOffset: affine.SampleOffset,
            LineOffset: affine.LineOffset,
            LongitudeOffset: affine.LongitudeOffset,
            LatitudeOffset: affine.LatitudeOffset,
            SampleScale: affine.SampleScale,
            LineScale: affine.LineScale,
            LongitudeScale: affine.LongitudeScale,
            LatitudeScale: affine.LatitudeScale,
            HeightOffset: affine.HeightOffset,
            HeightScale: affine.HeightScale,
            LineNumCoeff: coefficients?.LineNumCoeff,
            LineDenCoeff: coefficients?.LineDenCoeff,
            SampNumCoeff: coefficients?.SampNumCoeff,
            SampDenCoeff: coefficients?.SampDenCoeff);

    public static IReadOnlyList<PhotogrammetricControlPoint> ReadControlPoints(
        RasterSensorMetadata? metadata,
        int? defaultReferenceSrid = null)
    {
        if (metadata?.ExteriorOrientationJson is not { Length: > 0 } json)
        {
            return Array.Empty<PhotogrammetricControlPoint>();
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetArray(root, out var array, "controlPoints", "tiePoints", "gcps"))
            {
                return Array.Empty<PhotogrammetricControlPoint>();
            }

            var points = new List<PhotogrammetricControlPoint>(array.GetArrayLength());
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !TryGetObject(element, out var imageElement, "imagePoint", "sourcePoint") ||
                    !TryGetObject(element, out var referenceElement, "referencePoint", "targetPoint", "groundPoint"))
                {
                    continue;
                }

                if (!TryGetDouble(imageElement, "x", out var imageX) ||
                    !TryGetDouble(imageElement, "y", out var imageY) ||
                    !TryGetDouble(referenceElement, "x", out var referenceX) ||
                    !TryGetDouble(referenceElement, "y", out var referenceY))
                {
                    continue;
                }

                double? referenceZ = TryGetDouble(referenceElement, "z", out var z) ? z : null;
                var referenceSrid = ImageServerGeometryHelpers.ReadWkid(referenceElement) ?? defaultReferenceSrid;
                var imageSrid = ImageServerGeometryHelpers.ReadWkid(imageElement);

                points.Add(new PhotogrammetricControlPoint(
                    imageX, imageY, imageSrid,
                    referenceX, referenceY, referenceZ, referenceSrid));
            }

            return points;
        }
        catch (JsonException)
        {
            return Array.Empty<PhotogrammetricControlPoint>();
        }
    }

    public static SunGeometry? TryReadSunGeometry(RasterSensorMetadata? metadata)
    {
        if (metadata?.ExteriorOrientationJson is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            double? elevation = TryReadAny(root, out var e, "sunElevation", "sun_elevation", "sunElevationAngle", "solarElevation", "sun_elevation_angle")
                ? e
                : null;
            double? azimuth = TryReadAny(root, out var a, "sunAzimuth", "sun_azimuth", "solarAzimuth", "sun_azimuth_angle")
                ? a
                : null;

            // Illumination / look vector fallback: derive the elevation (and azimuth when absent)
            // from a {x, y, z} sun-direction vector when no explicit angle is supplied.
            if (elevation is null &&
                TryGetObject(root, out var vector, "sunDirection", "illuminationVector", "sunVector") &&
                TryGetDouble(vector, "x", out var vx) &&
                TryGetDouble(vector, "y", out var vy) &&
                TryGetDouble(vector, "z", out var vz))
            {
                var magnitude = Math.Sqrt((vx * vx) + (vy * vy) + (vz * vz));
                if (magnitude > 0)
                {
                    elevation = RadiansToDegrees(Math.Asin(Math.Clamp(Math.Abs(vz) / magnitude, -1d, 1d)));
                    azimuth ??= NormalizeBearingDegrees(RadiansToDegrees(Math.Atan2(vx, vy)));
                }
            }

            // Elevation must be a usable angle above the horizon; 0°/90° make tan(θ) degenerate,
            // and out-of-range values are not honest sun geometry.
            if (elevation is not { } elevationDegrees || elevationDegrees <= 0d || elevationDegrees >= 90d)
            {
                return null;
            }

            return new SunGeometry(elevationDegrees, azimuth);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double RadiansToDegrees(double radians) => radians * 180d / Math.PI;

    private static double NormalizeBearingDegrees(double degrees)
    {
        var normalized = degrees % 360d;
        return normalized < 0d ? normalized + 360d : normalized;
    }

    private static bool TryGetArray(JsonElement root, out JsonElement array, params string[] names)
    {
        var nameIndex = 0;
        while (nameIndex < names.Length)
        {
            if (root.TryGetProperty(names[nameIndex], out var candidate) &&
                candidate.ValueKind == JsonValueKind.Array)
            {
                array = candidate;
                return true;
            }

            nameIndex++;
        }

        array = default;
        return false;
    }

    private static bool TryGetObject(JsonElement root, out JsonElement value, params string[] names)
    {
        var nameIndex = 0;
        while (nameIndex < names.Length)
        {
            if (root.TryGetProperty(names[nameIndex], out var candidate) &&
                candidate.ValueKind == JsonValueKind.Object)
            {
                value = candidate;
                return true;
            }

            nameIndex++;
        }

        value = default;
        return false;
    }

    private static bool TryReadAny(JsonElement root, out double value, params string[] names)
    {
        var nameIndex = 0;
        while (nameIndex < names.Length)
        {
            if (TryGetDouble(root, names[nameIndex], out value))
            {
                return true;
            }

            nameIndex++;
        }

        value = 0;
        return false;
    }

    private static bool TryGetDouble(JsonElement root, string name, out double value)
    {
        value = 0;
        if (!root.TryGetProperty(name, out var element))
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Number when element.TryGetDouble(out value):
                return double.IsFinite(value);
            case JsonValueKind.String when double.TryParse(
                element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value):
                return double.IsFinite(value);
            default:
                return false;
        }
    }

    private static (CoefficientReadStatus Status, double[]? Values) ReadCoefficientArray(
        JsonElement root,
        string[] names)
    {
        for (var i = 0; i < names.Length; i++)
        {
            if (!root.TryGetProperty(names[i], out var element) || element.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            var parsed = ParseCoefficientElement(element);
            return parsed is not null
                ? (CoefficientReadStatus.Valid, parsed)
                : (CoefficientReadStatus.Invalid, null);
        }

        return (CoefficientReadStatus.Absent, null);
    }

    private static double[]? ParseCoefficientElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            return ParseCoefficientJsonArray(element);
        }

        if (element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } text)
        {
            return ParseCoefficientDelimitedString(text);
        }

        return null;
    }

    private static double[]? ParseCoefficientJsonArray(JsonElement element)
    {
        if (element.GetArrayLength() != RpcModel.PolynomialTermCount)
        {
            return null;
        }

        var coeffs = new double[RpcModel.PolynomialTermCount];
        var idx = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (ParseFiniteJsonNumber(item) is not { } parsed)
            {
                return null;
            }

            coeffs[idx++] = parsed;
        }

        return coeffs;
    }

    private static double[]? ParseCoefficientDelimitedString(string text)
    {
        var parts = text.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != RpcModel.PolynomialTermCount)
        {
            return null;
        }

        var coeffs = new double[RpcModel.PolynomialTermCount];
        for (var j = 0; j < RpcModel.PolynomialTermCount; j++)
        {
            if (!double.TryParse(parts[j], NumberStyles.Float, CultureInfo.InvariantCulture, out coeffs[j]) ||
                !double.IsFinite(coeffs[j]))
            {
                return null;
            }
        }

        return coeffs;
    }

    private static double? ParseFiniteJsonNumber(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var number))
        {
            return double.IsFinite(number) ? number : null;
        }

        if (item.ValueKind == JsonValueKind.String
            && double.TryParse(item.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            return parsed;
        }

        return null;
    }

    private enum CoefficientReadStatus
    {
        Absent,
        Valid,
        Invalid,
    }

    private readonly record struct RpcAffineTerms(
        double SampleOffset,
        double LineOffset,
        double LongitudeOffset,
        double LatitudeOffset,
        double SampleScale,
        double LineScale,
        double LongitudeScale,
        double LatitudeScale,
        double HeightOffset,
        double HeightScale);

    private sealed record RpcPolynomialCoefficients(
        double[] LineNumCoeff,
        double[] LineDenCoeff,
        double[] SampNumCoeff,
        double[] SampDenCoeff);
}

// These are stored control points, not points derived by feature matching.
internal readonly record struct PhotogrammetricControlPoint(
    double ImageX,
    double ImageY,
    int? ImageSrid,
    double ReferenceX,
    double ReferenceY,
    double? ReferenceZ,
    int? ReferenceSrid);

internal readonly record struct SunGeometry(double SunElevationDegrees, double? SunAzimuthDegrees);

internal readonly record struct RpcModel(
    double SampleOffset,
    double LineOffset,
    double LongitudeOffset,
    double LatitudeOffset,
    double SampleScale,
    double LineScale,
    double LongitudeScale,
    double LatitudeScale,
    double HeightOffset = 0d,
    double HeightScale = 1d,
    double[]? LineNumCoeff = null,
    double[]? LineDenCoeff = null,
    double[]? SampNumCoeff = null,
    double[]? SampDenCoeff = null)
{
    public const int PolynomialTermCount = 20;

    private const int MaxNewtonIterations = 15;
    private const double ResidualTolerance = 1e-9;
    private const double StepTolerance = 1e-12;
    private const double DeterminantTolerance = 1e-15;

    public bool HasPolynomialCoefficients =>
        LineNumCoeff is { Length: PolynomialTermCount } &&
        LineDenCoeff is { Length: PolynomialTermCount } &&
        SampNumCoeff is { Length: PolynomialTermCount } &&
        SampDenCoeff is { Length: PolynomialTermCount };

    public (double Longitude, double Latitude) ImageToGround(double sample, double line, double? height = null)
        => TryImageToGround(sample, line, height)
            ?? throw new InvalidOperationException("RPC image-to-ground inversion failed to converge.");

    public (double Longitude, double Latitude)? TryImageToGround(double sample, double line, double? height = null)
    {
        if (!double.IsFinite(sample) || !double.IsFinite(line) || (height.HasValue && !double.IsFinite(height.Value)))
        {
            return null;
        }

        var normalizedSample = (sample - SampleOffset) / SampleScale;
        var normalizedLine = (line - LineOffset) / LineScale;
        if (!double.IsFinite(normalizedSample) || !double.IsFinite(normalizedLine))
        {
            return null;
        }

        if (!HasPolynomialCoefficients)
        {
            var longitude = (normalizedSample * LongitudeScale) + LongitudeOffset;
            var latitude = (-normalizedLine * LatitudeScale) + LatitudeOffset;
            return double.IsFinite(longitude) && double.IsFinite(latitude) ? (longitude, latitude) : null;
        }

        var normalizedHeight = height.HasValue && !NumericTolerance.IsEffectivelyZero(HeightScale)
            ? (height.Value - HeightOffset) / HeightScale
            : 0d;
        if (!double.IsFinite(normalizedHeight))
        {
            return null;
        }

        return InvertPolynomial(normalizedSample, normalizedLine, normalizedHeight);
    }

    public (double Sample, double Line) GroundToImage(double longitude, double latitude, double? height = null)
        => TryGroundToImage(longitude, latitude, height)
            ?? throw new InvalidOperationException("RPC ground-to-image evaluation encountered a degenerate denominator or non-finite result.");

    public (double Sample, double Line)? TryGroundToImage(double longitude, double latitude, double? height = null)
    {
        if (!double.IsFinite(longitude) || !double.IsFinite(latitude) || (height.HasValue && !double.IsFinite(height.Value)))
        {
            return null;
        }

        var normalizedLongitude = (longitude - LongitudeOffset) / LongitudeScale;
        var normalizedLatitude = (latitude - LatitudeOffset) / LatitudeScale;
        if (!double.IsFinite(normalizedLongitude) || !double.IsFinite(normalizedLatitude))
        {
            return null;
        }

        if (!HasPolynomialCoefficients)
        {
            var sample = (normalizedLongitude * SampleScale) + SampleOffset;
            var line = (-normalizedLatitude * LineScale) + LineOffset;
            return double.IsFinite(sample) && double.IsFinite(line) ? (sample, line) : null;
        }

        var normalizedHeight = height.HasValue && !NumericTolerance.IsEffectivelyZero(HeightScale)
            ? (height.Value - HeightOffset) / HeightScale
            : 0d;

        var sampNumVal = EvaluatePolynomial(SampNumCoeff!, normalizedLongitude, normalizedLatitude, normalizedHeight);
        var sampDenVal = EvaluatePolynomial(SampDenCoeff!, normalizedLongitude, normalizedLatitude, normalizedHeight);
        var lineNumVal = EvaluatePolynomial(LineNumCoeff!, normalizedLongitude, normalizedLatitude, normalizedHeight);
        var lineDenVal = EvaluatePolynomial(LineDenCoeff!, normalizedLongitude, normalizedLatitude, normalizedHeight);
        if (NumericTolerance.IsEffectivelyZero(sampDenVal) || NumericTolerance.IsEffectivelyZero(lineDenVal))
        {
            return null;
        }

        var sampleResult = ((sampNumVal / sampDenVal) * SampleScale) + SampleOffset;
        var lineResult = ((lineNumVal / lineDenVal) * LineScale) + LineOffset;
        return double.IsFinite(sampleResult) && double.IsFinite(lineResult) ? (sampleResult, lineResult) : null;
    }

    private (double Longitude, double Latitude)? InvertPolynomial(
        double normalizedSample,
        double normalizedLine,
        double normalizedHeight)
    {
        var l = 0d;
        var p = 0d;
        var converged = false;

        for (var iteration = 0; iteration < MaxNewtonIterations; iteration++)
        {
            if (ComputeNewtonStep(new(l, p, normalizedHeight), normalizedSample, normalizedLine) is not { } step)
            {
                return null;
            }

            if (step.Converged)
            {
                converged = true;
                break;
            }

            l -= step.Dl;
            p -= step.Dp;
            if (!double.IsFinite(l) || !double.IsFinite(p))
            {
                return null;
            }

            if (Math.Abs(step.Dl) + Math.Abs(step.Dp) < StepTolerance)
            {
                break;
            }
        }

        if (!converged && !HasConvergedResidual(new(l, p, normalizedHeight), normalizedSample, normalizedLine))
        {
            return null;
        }

        var longitude = (l * LongitudeScale) + LongitudeOffset;
        var latitude = (p * LatitudeScale) + LatitudeOffset;
        return double.IsFinite(longitude) && double.IsFinite(latitude) ? (longitude, latitude) : null;
    }

    private NewtonStep? ComputeNewtonStep(NormalizedPoint point, double normalizedSample, double normalizedLine)
    {
        if (TryEvaluateRatioAndPartials(SampNumCoeff!, SampDenCoeff!, point) is not { } samp
            || TryEvaluateRatioAndPartials(LineNumCoeff!, LineDenCoeff!, point) is not { } ln)
        {
            return null;
        }

        var errSamp = samp.Ratio - normalizedSample;
        var errLine = ln.Ratio - normalizedLine;
        if (!double.IsFinite(errSamp) || !double.IsFinite(errLine))
        {
            return null;
        }

        if (Math.Abs(errSamp) + Math.Abs(errLine) < ResidualTolerance)
        {
            return new NewtonStep(0d, 0d, Converged: true);
        }

        var det = (samp.DRatioDl * ln.DRatioDp) - (samp.DRatioDp * ln.DRatioDl);
        if (!double.IsFinite(det) || Math.Abs(det) < DeterminantTolerance)
        {
            return null;
        }

        var dl = ((ln.DRatioDp * errSamp) - (samp.DRatioDp * errLine)) / det;
        var dp = ((-ln.DRatioDl * errSamp) + (samp.DRatioDl * errLine)) / det;
        return double.IsFinite(dl) && double.IsFinite(dp)
            ? new NewtonStep(dl, dp, Converged: false)
            : null;
    }

    private bool HasConvergedResidual(NormalizedPoint point, double normalizedSample, double normalizedLine)
    {
        if (TryEvaluateRatioAndPartials(SampNumCoeff!, SampDenCoeff!, point) is not { } samp
            || TryEvaluateRatioAndPartials(LineNumCoeff!, LineDenCoeff!, point) is not { } ln)
        {
            return false;
        }

        var residual = Math.Abs(samp.Ratio - normalizedSample) + Math.Abs(ln.Ratio - normalizedLine);
        return double.IsFinite(residual) && residual < ResidualTolerance;
    }

    // Standard NITF RPC00B 20-term cubic polynomial in normalized (L=longitude, P=latitude, H=height).
    internal static double EvaluatePolynomial(double[] c, double l, double p, double h)
    {
        var ll = l * l;
        var pp = p * p;
        var hh = h * h;

        return c[0]
            + (c[1] * l)
            + (c[2] * p)
            + (c[3] * h)
            + (c[4] * l * p)
            + (c[5] * l * h)
            + (c[6] * p * h)
            + (c[7] * ll)
            + (c[8] * pp)
            + (c[9] * hh)
            + (c[10] * p * l * h)
            + (c[11] * l * ll)
            + (c[12] * l * pp)
            + (c[13] * l * hh)
            + (c[14] * ll * p)
            + (c[15] * p * pp)
            + (c[16] * p * hh)
            + (c[17] * ll * h)
            + (c[18] * pp * h)
            + (c[19] * h * hh);
    }

    private static (double Value, double Dl, double Dp) EvaluatePolynomialWithPartials(
        double[] c,
        double l,
        double p,
        double h)
    {
        var ll = l * l;
        var pp = p * p;
        var hh = h * h;

        var val = EvaluatePolynomial(c, l, p, h);
        var dl = c[1]
            + (c[4] * p)
            + (c[5] * h)
            + (2d * c[7] * l)
            + (c[10] * p * h)
            + (3d * c[11] * ll)
            + (c[12] * pp)
            + (c[13] * hh)
            + (2d * c[14] * l * p)
            + (2d * c[17] * l * h);
        var dp = c[2]
            + (c[4] * l)
            + (c[6] * h)
            + (2d * c[8] * p)
            + (c[10] * l * h)
            + (2d * c[12] * l * p)
            + (c[14] * ll)
            + (3d * c[15] * pp)
            + (c[16] * hh)
            + (2d * c[18] * p * h);

        return (val, dl, dp);
    }

    private static (double Ratio, double DRatioDl, double DRatioDp)? TryEvaluateRatioAndPartials(
        double[] numCoeff,
        double[] denCoeff,
        NormalizedPoint point)
    {
        var (num, dNumDl, dNumDp) = EvaluatePolynomialWithPartials(numCoeff, point.L, point.P, point.H);
        var (den, dDenDl, dDenDp) = EvaluatePolynomialWithPartials(denCoeff, point.L, point.P, point.H);
        if (!double.IsFinite(num) || !double.IsFinite(den) || NumericTolerance.IsEffectivelyZero(den))
        {
            return null;
        }

        var invDen = 1d / den;
        var invDenSq = invDen * invDen;
        var ratio = num * invDen;
        var dRatioDl = ((dNumDl * den) - (num * dDenDl)) * invDenSq;
        var dRatioDp = ((dNumDp * den) - (num * dDenDp)) * invDenSq;
        return double.IsFinite(ratio) && double.IsFinite(dRatioDl) && double.IsFinite(dRatioDp)
            ? (ratio, dRatioDl, dRatioDp)
            : null;
    }

    private readonly record struct NormalizedPoint(double L, double P, double H);

    private readonly record struct NewtonStep(double Dl, double Dp, bool Converged);
}
