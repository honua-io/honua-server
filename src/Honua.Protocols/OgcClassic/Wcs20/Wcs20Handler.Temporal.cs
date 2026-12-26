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
    private static bool LooksLikeSpatialAxis(string subsetValue)
    {
        var trimmed = subsetValue.Trim();
        var open = trimmed.IndexOf('(', StringComparison.Ordinal);
        if (open <= 0)
        {
            return false;
        }

        return IsSpatialAxisLabel(trimmed[..open].Trim());
    }

    // WCS 2.0 temporal subsetting. The primary raster carries a single effective
    // acquisition instant (AcquisitionDate, falling back to CreatedAt). A
    // phenomenonTime slice or trim selects the coverage only when that instant
    // satisfies the requested window; otherwise the temporal window excludes the
    // coverage and we surface InvalidSubsetting per the WCS subsetting rules.
    private static bool TryApplyTemporalSubset(IQueryCollection query, RasterInfo raster, out WcsParameterError error)
    {
        error = default;

        var temporalSubsets = GetQueryValues(query, Wcs20Utilities.Parameters.Subset)
            .OfType<string>()
            .Where(value => !string.IsNullOrWhiteSpace(value) && IsTemporalSubset(value))
            .ToList();
        if (FindRepeatedTemporalAxis(temporalSubsets.Count) is { } repeated)
        {
            error = repeated;
            return false;
        }

        var acquisition = raster.AcquisitionDate ?? raster.CreatedAt;
        foreach (var rawValue in temporalSubsets)
        {
            if (!TryParseTemporalSubset(rawValue, out var low, out var high))
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                    "Temporal SUBSET must use phenomenonTime(\"instant\") or phenomenonTime(\"start\",\"end\") with ISO 8601 timestamps.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }

            if (acquisition < low || acquisition > high)
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                    "The requested phenomenonTime window does not intersect the coverage acquisition time.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }
        }

        // DATETIME (OGC API style) and TIME (classic) aliases select the same
        // single-acquisition coverage as SUBSET=phenomenonTime. They are additive
        // conveniences over the SUBSET temporal path and share its window semantics.
        if (!TryApplyTemporalAlias(query, Wcs20Utilities.Parameters.DateTime, acquisition, out error) ||
            !TryApplyTemporalAlias(query, Wcs20Utilities.Parameters.Time, acquisition, out error))
        {
            return false;
        }

        return true;
    }

    // The temporal axis, like any axis, may be named once per request (aliases included).
    private static WcsParameterError? FindRepeatedTemporalAxis(int temporalSubsetCount)
        => temporalSubsetCount <= 1
            ? null
            : new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidAxisLabel,
                "Duplicate phenomenonTime subset axis.",
                Wcs20Utilities.Parameters.Subset);

    private static bool TryApplyTemporalAlias(
        IQueryCollection query,
        string parameter,
        DateTimeOffset acquisition,
        out WcsParameterError error)
    {
        error = default;

        var raw = GetQueryValue(query, parameter);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!TryParseTemporalAlias(raw, out var low, out var high))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                $"{parameter} must be an ISO 8601 instant or a start/end interval (low/high, '..' for open-ended).",
                parameter);
            return false;
        }

        if (acquisition < low || acquisition > high)
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                $"The requested {parameter} window does not intersect the coverage acquisition time.",
                parameter);
            return false;
        }

        return true;
    }

    // Parses a DATETIME/TIME alias value: an instant (an ISO-8601 date), a closed or
    // half-open interval using the OGC '/' separator ("t0/t1", "../t1", "t0/.."),
    // or a comma-separated pair. Reuses the SUBSET temporal-bound parser so date-only
    // instants expand to a whole-day window consistently.
    private static bool TryParseTemporalAlias(string value, out DateTimeOffset low, out DateTimeOffset high)
    {
        low = default;
        high = default;

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        var separator = trimmed.Contains('/', StringComparison.Ordinal) ? '/' : ',';
        var parts = trimmed.Split(separator);
        if (parts.Length is < 1 or > 2)
        {
            return false;
        }

        if (parts.Length == 1)
        {
            return TryParseTemporalBound(parts[0], isLowerBound: true, out low) &&
                   TryParseTemporalBound(parts[0], isLowerBound: false, out high) &&
                   high >= low;
        }

        return TryParseTemporalBound(parts[0], isLowerBound: true, out low) &&
               TryParseTemporalBound(parts[1], isLowerBound: false, out high) &&
               high >= low;
    }

    private static bool TryParseTemporalSubset(string subsetValue, out DateTimeOffset low, out DateTimeOffset high)
    {
        low = default;
        high = default;

        var trimmed = subsetValue.Trim();
        var open = trimmed.IndexOf('(', StringComparison.Ordinal);
        if (open <= 0 || !trimmed.EndsWith(')'))
        {
            return false;
        }

        var inner = trimmed[(open + 1)..^1];
        var parts = SplitTopLevel(inner).ToArray();
        if (parts.Length is < 1 or > 2)
        {
            return false;
        }

        if (!TryParseTemporalBound(parts[0], isLowerBound: true, out low))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            // A slice selects the whole calendar resolution supplied (e.g. a bare
            // date covers the entire UTC day); reuse the upper bound for that span.
            return TryParseTemporalBound(parts[0], isLowerBound: false, out high) && high >= low;
        }

        if (!TryParseTemporalBound(parts[1], isLowerBound: false, out high) || high < low)
        {
            return false;
        }

        return true;
    }

    private static bool TryParseTemporalBound(string token, bool isLowerBound, out DateTimeOffset bound)
    {
        bound = default;
        var value = token.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value, "*", StringComparison.Ordinal) ||
            string.Equals(value, "..", StringComparison.Ordinal))
        {
            // Open-ended bound ('*' for WCS subset, '..' for OGC datetime intervals).
            bound = isLowerBound ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue;
            return true;
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            // A date-only token denotes the whole UTC day: the lower bound is the
            // start of the day, the upper bound the final instant before the next.
            if (!isLowerBound && IsDateOnly(value))
            {
                bound = EndOfUtcDay(parsed);
                return true;
            }

            bound = parsed;
            return true;
        }

        return false;
    }

    private static bool IsDateOnly(string value)
        => value.Length == 10 &&
           value[4] == '-' &&
           value[7] == '-' &&
           !value.Contains('T', StringComparison.Ordinal) &&
           !value.Contains(':', StringComparison.Ordinal);

    // The final calendar day has no next day to step back from, so it ends at MaxValue.
    private static DateTimeOffset EndOfUtcDay(DateTimeOffset startOfDay)
        => startOfDay.UtcDateTime.Date == DateTime.MaxValue.Date
            ? DateTimeOffset.MaxValue
            : startOfDay.AddDays(1).AddTicks(-1);

    // A trim wholly outside the coverage selects no cells; WCS 2.0 Core answers it with
    // InvalidSubsetting rather than handing the raster store an empty clip. The extent is
    // only comparable when the trim is in the coverage's native CRS and the extent is finite.
    private static bool TrimMissesCoverage(RasterInfo raster, CrsDefinition subsettingCrs, Envelope trim)
    {
        return IsNativeSubsettingCrs(raster, subsettingCrs) && NativeTrimMissesCoverage(raster, trim);
    }

    private static bool NativeTrimMissesCoverage(RasterInfo raster, Envelope trim)
    {
        if (!TryResolveExtent(raster, out var extent) ||
            !double.IsFinite(extent.XMin) || !double.IsFinite(extent.YMin) ||
            !double.IsFinite(extent.XMax) || !double.IsFinite(extent.YMax))
        {
            return false;
        }

        return trim.MaxX < extent.XMin || trim.MinX > extent.XMax || trim.MaxY < extent.YMin || trim.MinY > extent.YMax;
    }

    // The trimmed pixel dimensions of the native grid, or the full grid when the trim
    // cannot be measured against it.
    private static (int Width, int Height) ResolveBaseGrid(RasterInfo raster, Envelope? nativeTrim)
    {
        var fullGrid = (Math.Max(raster.Width, 1), Math.Max(raster.Height, 1));
        if (nativeTrim is not { } clip || !TryResolveExtent(raster, out var extent) ||
            // codeql[cs/equality-on-floats]: only an exactly axis-aligned grid can be bounded by envelope proportions
            (raster.GeoTransform is { Length: >= 6 } transform && (transform[2] != 0 || transform[4] != 0)))
        {
            return fullGrid;
        }

        var fullWidth = extent.XMax - extent.XMin;
        var fullHeight = extent.YMax - extent.YMin;
        if (!double.IsFinite(fullWidth) || !double.IsFinite(fullHeight) ||
            fullWidth <= 0 || fullHeight <= 0 || raster.Width <= 0 || raster.Height <= 0)
        {
            return fullGrid;
        }

        var clipWidth = Math.Min(clip.MaxX, extent.XMax) - Math.Max(clip.MinX, extent.XMin);
        var clipHeight = Math.Min(clip.MaxY, extent.YMax) - Math.Max(clip.MinY, extent.YMin);
        if (clipWidth < 0 || clipHeight < 0)
        {
            return fullGrid;
        }

        // Round each edge outward: a window narrower than N pixels can still
        // touch N+1 native cells when its edges are not aligned with the grid. A slice selects one cell.
        var width = Math.Max(1, Math.Ceiling((Math.Min(clip.MaxX, extent.XMax) - extent.XMin) / fullWidth * raster.Width) -
            Math.Floor((Math.Max(clip.MinX, extent.XMin) - extent.XMin) / fullWidth * raster.Width));
        var height = Math.Max(1, Math.Ceiling((Math.Min(clip.MaxY, extent.YMax) - extent.YMin) / fullHeight * raster.Height) -
            Math.Floor((Math.Max(clip.MinY, extent.YMin) - extent.YMin) / fullHeight * raster.Height));
        if (!double.IsFinite(width) || !double.IsFinite(height) ||
            width < 1 || height < 1 || width > int.MaxValue || height > int.MaxValue)
        {
            return fullGrid;
        }

        return ((int)width, (int)height);
    }
}
