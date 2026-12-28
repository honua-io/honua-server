// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Shared;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using Honua.Infrastructure.Rendering;

using Honua.Core.Features.Metadata.Services;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed partial class Wcs20Handler
{
    // Resolves SUBSETTINGCRS/BBOXCRS/OUTPUTCRS into the canonical subsetting CRS and the
    // output SRID. A client-supplied CRS is validated in two stages: it must parse
    // (malformed -> InvalidParameterValue) and, when explicitly supplied, must be a
    // member of the coverage's transformable CRS set advertised in GetCapabilities
    // (parseable-but-unsupported -> OutputCrs-NotSupported / SubsettingCrs-NotSupported,
    // OGC 11-053r1). The native CRS default is never rejected on membership grounds.
    // Kept internal + static for direct unit testing with a substituted supported set.
    internal static bool TryResolveRequestCrs(
        IQueryCollection query,
        RasterInfo raster,
        IReadOnlySet<int> supportedSrids,
        out CrsDefinition subsettingCrs,
        out int? outputSrid,
        out WcsParameterError error)
    {
        subsettingCrs = default;
        outputSrid = null;
        error = default;

        var nativeSrid = raster.Extent?.Srid ?? raster.Srid;
        if (!nativeSrid.HasValue || nativeSrid.Value <= 0)
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.NoApplicableCode,
                "Coverage CRS is not available.",
                Wcs20Utilities.Parameters.CoverageId);
            return false;
        }

        var subsettingCrsValue = GetQueryValue(query, Wcs20Utilities.Parameters.SubsettingCrs);
        var bboxCrsValue = GetQueryValue(query, Wcs20Utilities.Parameters.BBoxCrs);
        if (!string.IsNullOrWhiteSpace(subsettingCrsValue) && !string.IsNullOrWhiteSpace(bboxCrsValue) &&
            !string.Equals(subsettingCrsValue, bboxCrsValue, StringComparison.OrdinalIgnoreCase))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                "SUBSETTINGCRS and BBOXCRS must not conflict.",
                Wcs20Utilities.Parameters.SubsettingCrs);
            return false;
        }

        // Only a client-supplied subsetting/bbox CRS is validated against the supported
        // set; when neither is present the native CRS is used implicitly and always allowed.
        var suppliedSubsettingCrs = subsettingCrsValue ?? bboxCrsValue;
        var subsettingCrsLocator = !string.IsNullOrWhiteSpace(subsettingCrsValue)
            ? Wcs20Utilities.Parameters.SubsettingCrs
            : Wcs20Utilities.Parameters.BBoxCrs;

        var effectiveSubsettingCrs = suppliedSubsettingCrs
            ?? (nativeSrid.Value == 4326
                ? "CRS:84"
                : nativeSrid.Value.ToString(CultureInfo.InvariantCulture));
        if (!SpatialReferenceHelpers.TryParseCrsDefinition(effectiveSubsettingCrs, out subsettingCrs))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                "SUBSETTINGCRS must be a supported CRS identifier.",
                subsettingCrsLocator);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(suppliedSubsettingCrs) && !supportedSrids.Contains(subsettingCrs.Srid))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.SubsettingCrsNotSupported,
                $"'{suppliedSubsettingCrs}' is not a supported subsetting CRS for this coverage.",
                subsettingCrsLocator);
            return false;
        }

        var outputCrsValue = GetQueryValue(query, Wcs20Utilities.Parameters.OutputCrs);
        if (!string.IsNullOrWhiteSpace(outputCrsValue))
        {
            if (!SpatialReferenceHelpers.TryParseCrsDefinition(outputCrsValue, out var outputCrs))
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                    "OUTPUTCRS must be a supported CRS identifier.",
                    Wcs20Utilities.Parameters.OutputCrs);
                return false;
            }

            if (!supportedSrids.Contains(outputCrs.Srid))
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.OutputCrsNotSupported,
                    $"'{outputCrsValue}' is not a supported output CRS for this coverage.",
                    Wcs20Utilities.Parameters.OutputCrs);
                return false;
            }

            outputSrid = outputCrs.Srid;
        }
        else if (!string.IsNullOrWhiteSpace(suppliedSubsettingCrs))
        {
            outputSrid = subsettingCrs.Srid;
        }

        return true;
    }

    internal static bool TryParseSubsetEnvelope(
        StringValues subsetValues,
        RasterInfo raster,
        CrsDefinition subsettingCrs,
        out Envelope envelope,
        out WcsParameterError error)
    {
        envelope = default!;
        error = default;

        if (!TryResolveExtent(raster, out var extent))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.NoApplicableCode,
                "Coverage extent is required when SUBSET is supplied.",
                Wcs20Utilities.Parameters.Subset);
            return false;
        }

        if (FindDuplicateSubsetAxis(subsetValues) is { } duplicate)
        {
            error = duplicate;
            return false;
        }

        double? minX = null;
        double? maxX = null;
        double? minY = null;
        double? maxY = null;
        var hasSlice = false;

        foreach (var subsetValue in subsetValues)
        {
            if (string.IsNullOrWhiteSpace(subsetValue))
            {
                continue;
            }

            if (!TryParseSingleSubset(subsetValue, out var axis, out var low, out var high, out var isSlice))
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                    "SUBSET values must use axis(low) or axis(low,high) syntax.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }

            if (string.Equals(axis, "x", StringComparison.Ordinal))
            {
                if (minX.HasValue)
                {
                    error = new WcsParameterError(
                        Wcs20Utilities.ExceptionCodes.InvalidAxisLabel,
                        "Duplicate X/E/Long subset axis.",
                        Wcs20Utilities.Parameters.Subset);
                    return false;
                }

                hasSlice |= isSlice;
                if (low > high)
                {
                    error = new WcsParameterError(
                        Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                        "X/E/Long subset lower bound must be less than or equal to the upper bound.",
                        Wcs20Utilities.Parameters.Subset);
                    return false;
                }

                minX = low;
                maxX = high;
            }
            else if (string.Equals(axis, "y", StringComparison.Ordinal))
            {
                if (minY.HasValue)
                {
                    error = new WcsParameterError(
                        Wcs20Utilities.ExceptionCodes.InvalidAxisLabel,
                        "Duplicate Y/N/Lat subset axis.",
                        Wcs20Utilities.Parameters.Subset);
                    return false;
                }

                hasSlice |= isSlice;
                if (low > high)
                {
                    error = new WcsParameterError(
                        Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                        "Y/N/Lat subset lower bound must be less than or equal to the upper bound.",
                        Wcs20Utilities.Parameters.Subset);
                    return false;
                }

                minY = low;
                maxY = high;
            }
            else
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidAxisLabel,
                    $"Unsupported SUBSET axis label '{axis}'. Supported labels are x, y, E, N, Long, Lon, and Lat.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }
        }

        var hasXAxis = minX.HasValue;
        var hasYAxis = minY.HasValue;
        if (!hasXAxis && !hasYAxis)
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                "SUBSET must include at least one supported axis.",
                Wcs20Utilities.Parameters.Subset);
            return false;
        }

        var hasUnboundedLimit = new[] { minX, maxX, minY, maxY }.Any(limit => limit is { } value && double.IsInfinity(value));
        if ((hasXAxis != hasYAxis || hasUnboundedLimit || hasSlice) && !IsNativeSubsettingCrs(raster, subsettingCrs))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                "A single-axis SUBSET, a slice, or a '*' trim limit requires SUBSETTINGCRS or BBOXCRS to match the coverage native CRS.",
                Wcs20Utilities.Parameters.Subset);
            return false;
        }

        var resolvedMinX = ResolveTrimLimit(minX, double.NegativeInfinity, extent.XMin);
        var resolvedMaxX = ResolveTrimLimit(maxX, double.PositiveInfinity, extent.XMax);
        var resolvedMinY = ResolveTrimLimit(minY, double.NegativeInfinity, extent.YMin);
        var resolvedMaxY = ResolveTrimLimit(maxY, double.PositiveInfinity, extent.YMax);

        return TryCreateEnvelope(
            resolvedMinX,
            resolvedMinY,
            resolvedMaxX,
            resolvedMaxY,
            subsettingCrs,
            AxisOrder.EastNorth,
            allowEqualBounds: true,
            Wcs20Utilities.Parameters.Subset,
            out envelope,
            out error);
    }

    // An absent axis or an unbounded limit falls back to the coverage edge on that side.
    private static double ResolveTrimLimit(double? requested, double unbounded, double coverageEdge)
        => requested is { } value && !(double.IsInfinity(value) && double.IsNegative(value) == double.IsNegative(unbounded))
            ? value
            : coverageEdge;

    private static bool IsNativeSubsettingCrs(RasterInfo raster, CrsDefinition subsettingCrs)
    {
        var nativeSrid = raster.Extent?.Srid ?? raster.Srid;
        return nativeSrid == subsettingCrs.Srid;
    }

    // A repeated axis is reported as InvalidAxisLabel before any single subset is judged,
    // so a duplicate slice is not misreported as an invalid bound.
    private static WcsParameterError? FindDuplicateSubsetAxis(StringValues subsetValues)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var subsetValue in subsetValues)
        {
            if (string.IsNullOrWhiteSpace(subsetValue)
                || Wcs20Utilities.ReadSubsetAxis(subsetValue.Trim()) is not { Axis: var axis }
                || axis is not ("x" or "y")
                || seen.Add(axis))
            {
                continue;
            }

            return new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidAxisLabel,
                axis == "x" ? "Duplicate X/E/Long subset axis." : "Duplicate Y/N/Lat subset axis.",
                Wcs20Utilities.Parameters.Subset);
        }

        return null;
    }

    private static bool TryParseSingleSubset(
        string subset,
        out string normalizedAxis,
        out double low,
        out double high,
        out bool isSlice)
    {
        normalizedAxis = string.Empty;
        low = 0;
        high = 0;
        isSlice = false;

        var trimmed = subset.Trim();
        if (Wcs20Utilities.ReadSubsetAxis(trimmed) is not { } axis)
        {
            return false;
        }

        normalizedAxis = axis.Axis;
        var values = trimmed[(axis.Open + 1)..^1].Split(",", StringSplitOptions.TrimEntries);
        if (values.Length == 1)
        {
            isSlice = true;
            if (!double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out low))
            {
                return false;
            }

            high = low;
        }
        else
        {
            var lowLimit = values.Length == 2 ? ParseTrimLimit(values[0], double.NegativeInfinity) : null;
            var highLimit = values.Length == 2 ? ParseTrimLimit(values[1], double.PositiveInfinity) : null;
            if (lowLimit is null || highLimit is null)
            {
                return false;
            }

            low = lowLimit.Value;
            high = highLimit.Value;
        }

        return true;
    }

    // '*' leaves that side of a trim unbounded (WCS 2.0 KVP binding).
    private static double? ParseTrimLimit(string token, double unbounded)
    {
        if (string.Equals(token, "*", StringComparison.Ordinal))
        {
            return unbounded;
        }

        return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit)
            && double.IsFinite(limit)
            ? limit
            : null;
    }
}
