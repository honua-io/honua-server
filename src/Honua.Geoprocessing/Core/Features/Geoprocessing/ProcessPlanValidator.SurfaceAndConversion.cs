// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // gdaldem emits degrees by default and percent slope under -p; radians are
    // not a first-class gdaldem output, so the native worker rejects them up
    // front. The validator stays in lockstep so plans accepted here are also
    // accepted by the executor at runtime.
    private static readonly HashSet<string> SurfaceSlopeUnitValues =
        new(ProcessValueDomains.SurfaceSlopeUnit, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RasterFormatValues =
        new(ProcessValueDomains.RasterFormat, StringComparer.OrdinalIgnoreCase);

    // Euclidean-distance units the native worker passes to gdal_proximity -distunits.
    private static readonly HashSet<string> ProximityDistanceUnitValues =
        new(ProcessValueDomains.ProximityDistanceUnit, StringComparer.OrdinalIgnoreCase);

    // conversion.polygonize pixel connectedness; numeric tokens, so ordinal.
    private static readonly HashSet<string> PolygonizeConnectednessValues =
        new(ProcessValueDomains.PolygonizeConnectedness, StringComparer.Ordinal);

    private static readonly HashSet<string> GeometryFormatValues =
        new(ProcessValueDomains.GeometryFormat, StringComparer.OrdinalIgnoreCase);

    private static void ValidateSurfaceSlopeSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);

        if (step.Inputs.TryGetValue("units", out var unitsRaw)
            && !string.IsNullOrWhiteSpace(unitsRaw)
            && !SurfaceSlopeUnitValues.Contains(unitsRaw.Trim()))
        {
            AddEnumViolation(step, "units", unitsRaw, "degrees, percent", violations);
        }

        RequirePositiveFiniteDouble(step, "zFactor", violations);
    }

    private static void ValidateSurfaceHillshadeSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);
        RequireDoubleInClosedRange(step, "azimuth", 0d, 360d, "degrees", violations);
        RequireDoubleInClosedRange(step, "altitude", 0d, 90d, "degrees", violations);
        RequirePositiveFiniteDouble(step, "zFactor", violations);
    }

    private static void ValidateSurfaceRugositySemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);
        RequireIntExactly(step, "windowRadius", 1, violations);
    }

    private static void ValidateProximityEuclideanDistanceSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'source' is a declared-required input enforced by the base type-validator.
        RequirePositiveFiniteDouble(step, "maxDistance", violations);

        if (step.Inputs.TryGetValue("distUnits", out var distUnits)
            && !string.IsNullOrWhiteSpace(distUnits)
            && !ProximityDistanceUnitValues.Contains(distUnits.Trim()))
        {
            AddEnumViolation(step, "distUnits", distUnits, "GEO, PIXEL", violations);
        }

        if (step.Inputs.TryGetValue("values", out var values) && !string.IsNullOrWhiteSpace(values))
        {
            var parts = values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0 || parts.Any(p => !long.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
            {
                AddRangeViolationIfNew(step, "values", "expected one or more comma-separated integer pixel values", violations);
            }
        }
    }

    private static void ValidateSurfaceContourSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'source' and 'interval' are declared-required inputs enforced by the base
        // type-validator.
        RequirePositiveFiniteDouble(step, "interval", violations);
        RequireFiniteDouble(step, "base", violations);
    }

    private static void ValidateSurfaceViewshedSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'source', 'observerX', 'observerY' are declared-required inputs enforced by
        // the base type-validator.
        RequireFiniteDouble(step, "observerX", violations);
        RequireFiniteDouble(step, "observerY", violations);
        RequireNonNegativeFiniteDouble(step, "observerHeight", violations);
        RequireNonNegativeFiniteDouble(step, "targetHeight", violations);
        RequirePositiveFiniteDouble(step, "maxDistance", violations);
    }

    private static void ValidateConversionPolygonizeSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'source' is a declared-required input enforced by the base type-validator.
        RequireIntAtLeast(step, "band", 1, violations);

        if (step.Inputs.TryGetValue("connectedness", out var conn)
            && !string.IsNullOrWhiteSpace(conn)
            && !PolygonizeConnectednessValues.Contains(conn.Trim()))
        {
            AddEnumViolation(step, "connectedness", conn, "4, 8", violations);
        }

        if (step.Inputs.TryGetValue("fieldName", out var fieldName)
            && !string.IsNullOrWhiteSpace(fieldName)
            && !IsValidGdalFieldName(fieldName))
        {
            AddRangeViolationIfNew(step, "fieldName", "must match ^[A-Za-z_][A-Za-z0-9_]*$", violations);
        }
    }

    private static void ValidateConversionRasterizeSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'source' is a declared-required input enforced by the base type-validator.
        var hasBurn = step.Inputs.TryGetValue("burnValue", out var burn) && !string.IsNullOrWhiteSpace(burn);
        var hasAttribute = step.Inputs.TryGetValue("attribute", out var attribute) && !string.IsNullOrWhiteSpace(attribute);
        if (hasBurn == hasAttribute)
        {
            AddRangeViolationIfNew(step, "burnValue", "supply exactly one of 'burnValue' or 'attribute'", violations);
        }

        RequireFiniteDouble(step, "burnValue", violations);
        if (hasAttribute && !IsValidGdalFieldName(attribute!))
        {
            AddRangeViolationIfNew(step, "attribute", "must match ^[A-Za-z_][A-Za-z0-9_]*$", violations);
        }

        var hasCellSize = step.Inputs.TryGetValue("cellSize", out var cell) && !string.IsNullOrWhiteSpace(cell);
        var hasWidth = step.Inputs.TryGetValue("width", out var width) && !string.IsNullOrWhiteSpace(width);
        var hasHeight = step.Inputs.TryGetValue("height", out var height) && !string.IsNullOrWhiteSpace(height);
        if (hasCellSize && (hasWidth || hasHeight))
        {
            AddRangeViolationIfNew(step, "cellSize", "supply either 'cellSize' or 'width'+'height', not both", violations);
        }
        else if (!hasCellSize && !(hasWidth && hasHeight))
        {
            AddRangeViolationIfNew(step, "cellSize", "supply either 'cellSize' or both 'width' and 'height' to define the output grid", violations);
        }

        RequirePositiveFiniteDouble(step, "cellSize", violations);
        RequireIntAtLeast(step, "width", 1, violations);
        RequireIntAtLeast(step, "height", 1, violations);
        RequireFiniteDouble(step, "nodata", violations);
    }

    // Mirror of GdalFieldName.IsValid in the worker.
    private static bool IsValidGdalFieldName(string value)
    {
        var token = value.Trim();
        if (token.Length is 0 or > 128 || !(char.IsAsciiLetter(token[0]) || token[0] == '_'))
        {
            return false;
        }

        return token.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static void ValidateGeometryFormatConversionSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("target", out var targetRaw)
            && !string.IsNullOrWhiteSpace(targetRaw)
            && !GeometryFormatValues.Contains(targetRaw.Trim()))
        {
            AddEnumViolation(step, "target", targetRaw, "wkt, geojson, wkb, ewkt", violations);
        }
    }

    private static void ValidateConversionRasterFormatSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);

        if (step.Inputs.TryGetValue("targetFormat", out var targetFormatRaw)
            && !string.IsNullOrWhiteSpace(targetFormatRaw)
            && !RasterFormatValues.Contains(targetFormatRaw.Trim()))
        {
            AddEnumViolation(step, "targetFormat", targetFormatRaw, "GTiff, PNG, JPEG, COG", violations);
        }
    }

    // pcloud.translate decompresses LAZ/COPC and, when a projected source CRS is
    // supplied, reprojects to EPSG:4979. 'source' is a declared-required
    // base64 input enforced by the base type-validator. 'sourceSrs' is optional;
    // when present it must match the conservative CRS-token allow-shape the native
    // PdalPointCloudConvertJobExecutor enforces (a bare positive EPSG integer or
    // an AUTHORITY:CODE token), so a plan accepted here is also accepted by the
    // worker rather than failing at the CLI boundary.
    private static void ValidatePointCloudTranslateSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("sourceSrs", out var sourceSrs)
            && !string.IsNullOrWhiteSpace(sourceSrs)
            && !IsValidCrsToken(sourceSrs))
        {
            AddRangeViolationIfNew(step, "sourceSrs",
                $"expected an EPSG code (e.g. '32610' or 'EPSG:32610') or an AUTHORITY:CODE token, got '{sourceSrs}'",
                violations);
        }
    }

    // Conservative CRS-token allow-shape mirroring
    // PdalPointCloudConvertJobExecutor.IsValidSrsToken: a bare positive integer
    // (EPSG code) or an AUTHORITY:CODE token with alphanumeric, bounded segments.
    // Blocks shell-influencing values and arbitrary PROJ strings at submit time.
    private static bool IsValidCrsToken(string value)
    {
        var token = value.Trim();
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg) && epsg > 0)
        {
            return true;
        }

        var parts = token.Split(':', 2);
        if (parts.Length != 2)
        {
            return false;
        }

        var authority = parts[0];
        var code = parts[1];
        if (authority.Length is 0 or > 16 || !authority.All(char.IsLetterOrDigit))
        {
            return false;
        }

        return code.Length is > 0 and <= 16 && code.All(char.IsLetterOrDigit);
    }
}
