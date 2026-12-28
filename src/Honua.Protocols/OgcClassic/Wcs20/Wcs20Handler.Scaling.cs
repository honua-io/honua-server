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
    // WCS 2.0 Scaling extension coordinator. At most one scaling operator may be
    // supplied per request (SCALESIZE, SCALEFACTOR, SCALEAXES, or SCALEEXTENT);
    // each resolves to explicit output width/height in pixels so the shared raster
    // export pipeline resamples the (possibly subset-trimmed) base grid uniformly.
    internal static bool TryResolveScaling(
        IQueryCollection query,
        int baseWidth,
        int baseHeight,
        out int? width,
        out int? height,
        out WcsParameterError error)
    {
        width = null;
        height = null;
        error = default;

        var scaleSize = GetQueryValue(query, Wcs20Utilities.Parameters.ScaleSize);
        var scaleFactor = GetQueryValue(query, Wcs20Utilities.Parameters.ScaleFactor);
        var scaleAxes = GetQueryValue(query, Wcs20Utilities.Parameters.ScaleAxes);
        var scaleExtent = GetQueryValue(query, Wcs20Utilities.Parameters.ScaleExtent);

        var supplied = new[] { scaleSize, scaleFactor, scaleAxes, scaleExtent }
            .Count(value => !string.IsNullOrWhiteSpace(value));
        if (supplied > 1)
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                "Specify at most one of SCALESIZE, SCALEFACTOR, SCALEAXES, or SCALEEXTENT.",
                Wcs20Utilities.Parameters.ScaleSize);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(scaleFactor))
        {
            return TryResolveScaleFactor(scaleFactor, baseWidth, baseHeight, out width, out height, out error);
        }

        if (!string.IsNullOrWhiteSpace(scaleAxes))
        {
            return TryResolveScaleAxes(scaleAxes, baseWidth, baseHeight, out width, out height, out error);
        }

        if (!string.IsNullOrWhiteSpace(scaleExtent))
        {
            return TryResolveScaleExtent(scaleExtent, baseWidth, baseHeight, out width, out height, out error);
        }

        var resolved = TryResolveScaleSize(query, out width, out height, out error);
        if (width.HasValue || height.HasValue)
        {
            (width, height) = (width ?? baseWidth, height ?? baseHeight);
        }

        return resolved;
    }

    // WCS 2.0 Scaling extension (SCALEFACTOR, OGC 12-039): a single positive factor scaling
    // every spatial axis of the base grid uniformly, e.g. SCALEFACTOR=0.5 halves each axis.
    private static bool TryResolveScaleFactor(
        string value,
        int baseWidth,
        int baseHeight,
        out int? width,
        out int? height,
        out WcsParameterError error)
    {
        width = null;
        height = null;
        error = default;

        if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) ||
            !double.IsFinite(factor) ||
            factor <= 0)
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidScaleFactor,
                $"SCALEFACTOR '{value}' must be a positive number.",
                Wcs20Utilities.Parameters.ScaleFactor);
            return false;
        }

        if (!CoverageScaling.TryResolveFactor(baseWidth, baseHeight, factor, out var resolved))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                $"SCALEFACTOR '{value}' exceeds the maximum output grid size.",
                Wcs20Utilities.Parameters.ScaleFactor);
            return false;
        }

        width = resolved.Width;
        height = resolved.Height;
        return true;
    }

    // WCS 2.0 Scaling extension (SCALEAXES, OGC 12-039): per-axis positive factors, e.g.
    // SCALEAXES=x(0.5),y(2) halves x and doubles y. Omitted axes keep their base size.
    private static bool TryResolveScaleAxes(
        string value,
        int baseWidth,
        int baseHeight,
        out int? width,
        out int? height,
        out WcsParameterError error)
    {
        width = null;
        height = null;
        error = default;

        double? xFactor = null;
        double? yFactor = null;
        foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryParseSingleSubset(token, out var axis, out var factor, out _, out var isSlice) || !isSlice)
            {
                error = CreateScaleAxesError(token, Wcs20Utilities.ExceptionCodes.InvalidScaleFactor);
                return false;
            }

            if (string.Equals(axis, "x", StringComparison.Ordinal))
            {
                if (xFactor.HasValue)
                {
                    error = CreateScaleAxesError("duplicate x axis", Wcs20Utilities.ExceptionCodes.InvalidAxisLabel);
                    return false;
                }

                if (!double.IsFinite(factor) || factor <= 0)
                {
                    error = CreateScaleAxesError(token, Wcs20Utilities.ExceptionCodes.InvalidScaleFactor);
                    return false;
                }

                xFactor = factor;
            }
            else if (string.Equals(axis, "y", StringComparison.Ordinal))
            {
                if (yFactor.HasValue)
                {
                    error = CreateScaleAxesError("duplicate y axis", Wcs20Utilities.ExceptionCodes.InvalidAxisLabel);
                    return false;
                }

                if (!double.IsFinite(factor) || factor <= 0)
                {
                    error = CreateScaleAxesError(token, Wcs20Utilities.ExceptionCodes.InvalidScaleFactor);
                    return false;
                }

                yFactor = factor;
            }
            else
            {
                error = CreateScaleAxesError(token, Wcs20Utilities.ExceptionCodes.ScaleAxisUndefined);
                return false;
            }
        }

        if (!CoverageScaling.TryResolveAxes(baseWidth, baseHeight, xFactor, yFactor, out var resolved))
        {
            error = CreateScaleAxesError(value, Wcs20Utilities.ExceptionCodes.InvalidParameterValue);
            return false;
        }

        width = resolved.Width;
        height = resolved.Height;
        return true;
    }

    // WCS 2.0 Scaling extension (SCALEEXTENT): explicit per-axis output grid sizes
    // using a grid-coordinate interval, e.g. SCALEEXTENT=x(0,511),y(0,255). The
    // span (high-low+1) becomes the output size for that axis; omitted axes keep
    // their base size.
    private static bool TryResolveScaleExtent(
        string value,
        int baseWidth,
        int baseHeight,
        out int? width,
        out int? height,
        out WcsParameterError error)
    {
        width = null;
        height = null;
        error = default;

        int? xSize = null;
        int? ySize = null;
        foreach (var token in SplitTopLevel(value))
        {
            if (!TryParseScaleExtentInterval(token, out var axis, out var size, out var intervalErrorCode))
            {
                error = CreateScaleExtentError(token, intervalErrorCode);
                return false;
            }

            if (string.Equals(axis, "x", StringComparison.Ordinal))
            {
                if (xSize.HasValue)
                {
                    error = CreateScaleExtentError("duplicate x axis", Wcs20Utilities.ExceptionCodes.InvalidAxisLabel);
                    return false;
                }

                xSize = size;
            }
            else if (string.Equals(axis, "y", StringComparison.Ordinal))
            {
                if (ySize.HasValue)
                {
                    error = CreateScaleExtentError("duplicate y axis", Wcs20Utilities.ExceptionCodes.InvalidAxisLabel);
                    return false;
                }

                ySize = size;
            }
            else
            {
                error = CreateScaleExtentError(token, Wcs20Utilities.ExceptionCodes.ScaleAxisUndefined);
                return false;
            }
        }

        if (!CoverageScaling.TryResolveExtent(baseWidth, baseHeight, xSize, ySize, out var resolved))
        {
            error = CreateScaleExtentError(value, Wcs20Utilities.ExceptionCodes.InvalidExtent);
            return false;
        }

        width = resolved.Width;
        height = resolved.Height;
        return true;
    }

    // SCALEEXTENT uses comma-separated axis(low,high) intervals. The caller
    // tokenises with SplitTopLevel so the comma inside the (low,high) pair is
    // preserved and each token is a complete axis interval.
    private static bool TryParseScaleExtentInterval(
        string token,
        out string axis,
        out int size,
        out string exceptionCode)
    {
        axis = string.Empty;
        size = 0;
        exceptionCode = Wcs20Utilities.ExceptionCodes.InvalidExtent;

        // The Scaling extension writes the interval as low:high; low,high is accepted as well.
        if (!TryParseSingleSubset(token.Replace(':', ','), out axis, out var low, out var high, out var isSlice))
        {
            return false;
        }

        if (!string.Equals(axis, "x", StringComparison.Ordinal) &&
            !string.Equals(axis, "y", StringComparison.Ordinal))
        {
            exceptionCode = Wcs20Utilities.ExceptionCodes.ScaleAxisUndefined;
            return false;
        }

        if (isSlice ||
            !NumericTolerance.IsWholeNumber(low) ||
            !NumericTolerance.IsWholeNumber(high) ||
            high < low)
        {
            return false;
        }

        // Check the floating-point span before narrowing either endpoint. Large
        // finite coordinates can overflow integer subtraction or casts.
        var span = high - low + 1;
        if (!double.IsFinite(span) || span <= 0 || span > int.MaxValue)
        {
            exceptionCode = Wcs20Utilities.ExceptionCodes.InvalidParameterValue;
            return false;
        }

        size = (int)span;
        return true;
    }

    // Splits on commas that sit outside parentheses so axis intervals such as
    // x(0,511) survive intact while the axis separator comma still splits.
    private static IEnumerable<string> SplitTopLevel(string value)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == ',' && depth == 0)
            {
                var token = value[start..i].Trim();
                if (token.Length > 0)
                {
                    yield return token;
                }

                start = i + 1;
            }
        }

        var last = value[start..].Trim();
        if (last.Length > 0)
        {
            yield return last;
        }
    }

    private static WcsParameterError CreateScaleAxesError(string token, string exceptionCode)
        => new(
            exceptionCode,
            $"SCALEAXES '{token}' must use axis(factor) with a positive factor on the x/E/Long or y/N/Lat axis.",
            Wcs20Utilities.Parameters.ScaleAxes);

    private static WcsParameterError CreateScaleExtentError(string token, string exceptionCode)
        => new(
            exceptionCode,
            $"SCALEEXTENT '{token}' must use axis(low:high) grid intervals on the x/E/Long or y/N/Lat axis.",
            Wcs20Utilities.Parameters.ScaleExtent);

    // WCS 2.0 Scaling extension (SCALESIZE): sets an explicit output grid size per axis,
    // e.g. SCALESIZE=x(512),y(256). The x/E/Long axis maps to output width and y/N/Lat to
}
