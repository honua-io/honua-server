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
    // output height. Only the unambiguous explicit-size form is supported.
    private static bool TryResolveScaleSize(
        IQueryCollection query,
        out int? width,
        out int? height,
        out WcsParameterError error)
    {
        width = null;
        height = null;
        error = default;

        var values = GetQueryValues(query, Wcs20Utilities.Parameters.ScaleSize);
        foreach (var rawValue in values)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            foreach (var token in rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!TryParseSingleSubset(token, out var axis, out var size, out _, out var isSlice) || !isSlice)
                {
                    error = CreateScaleSizeError(token, Wcs20Utilities.ExceptionCodes.InvalidScaleFactor);
                    return false;
                }

                if (!string.Equals(axis, "x", StringComparison.Ordinal) &&
                    !string.Equals(axis, "y", StringComparison.Ordinal))
                {
                    error = CreateScaleSizeError(token, Wcs20Utilities.ExceptionCodes.ScaleAxisUndefined);
                    return false;
                }

                if (size <= 0 || !NumericTolerance.IsWholeNumber(size))
                {
                    error = CreateScaleSizeError(token, Wcs20Utilities.ExceptionCodes.InvalidScaleFactor);
                    return false;
                }

                if (size > MaxWcsOutputDimension)
                {
                    error = CreateScaleSizeError(token, Wcs20Utilities.ExceptionCodes.InvalidParameterValue);
                    return false;
                }

                // size has passed the > 0 and <= MaxWcsOutputDimension guards above, so the
                // cast to int is safe (MaxWcsOutputDimension is well within int range).
                var target = (int)size;
                if (string.Equals(axis, "x", StringComparison.Ordinal))
                {
                    if (width.HasValue)
                    {
                        error = CreateScaleSizeError("duplicate x axis", Wcs20Utilities.ExceptionCodes.InvalidAxisLabel);
                        return false;
                    }

                    width = target;
                }
                else
                {
                    if (height.HasValue)
                    {
                        error = CreateScaleSizeError("duplicate y axis", Wcs20Utilities.ExceptionCodes.InvalidAxisLabel);
                        return false;
                    }

                    height = target;
                }
            }
        }

        return true;
    }

    private static WcsParameterError CreateScaleSizeError(string token, string exceptionCode)
        => new(
            exceptionCode,
            $"SCALESIZE '{token}' must use axis(size) with a positive integer size on the x/E/Long or y/N/Lat axis.",
            Wcs20Utilities.Parameters.ScaleSize);

    // WCS 2.0 Range Subsetting extension: RANGESUBSET selects coverage range-type fields,
    // which DescribeCoverage advertises as band1..bandN. Accepts a comma list of field
    // names and band1:bandN intervals.
    internal static bool TryResolveRangeSubset(
        IQueryCollection query,
        RasterInfo raster,
        out int[]? bands,
        out WcsParameterError error)
    {
        bands = null;
        error = default;

        var rangeSubset = GetQueryValue(query, Wcs20Utilities.Parameters.RangeSubset);
        if (string.IsNullOrWhiteSpace(rangeSubset))
        {
            return true;
        }

        var bandCount = Math.Max(raster.BandCount, 1);
        var selected = new List<int>(Math.Min(bandCount, 16));
        var seenBands = new HashSet<int>();
        var rangeSpan = rangeSubset.AsSpan();
        foreach (var segment in rangeSpan.Split(','))
        {
            var tokenSpan = rangeSpan[segment].Trim();
            if (tokenSpan.IsEmpty)
            {
                continue;
            }

            var token = tokenSpan.ToString();
            var intervalSeparator = token.IndexOf(':');
            if (intervalSeparator >= 0)
            {
                if (!TryParseBandField(token[..intervalSeparator], bandCount, out var low) ||
                    !TryParseBandField(token[(intervalSeparator + 1)..], bandCount, out var high) ||
                    low > high)
                {
                    error = CreateRangeSubsetError(token);
                    return false;
                }

                for (var band = low; band <= high; band++)
                {
                    if (!seenBands.Add(band) || selected.Count >= bandCount)
                    {
                        error = CreateDuplicateRangeSubsetError(token);
                        return false;
                    }

                    selected.Add(band);
                }
            }
            else if (TryParseBandField(token, bandCount, out var band))
            {
                if (!seenBands.Add(band) || selected.Count >= bandCount)
                {
                    error = CreateDuplicateRangeSubsetError(token);
                    return false;
                }

                selected.Add(band);
            }
            else
            {
                error = CreateRangeSubsetError(token);
                return false;
            }
        }

        bands = selected.Count == 0 ? null : selected.ToArray();
        return true;
    }

    private static WcsParameterError CreateDuplicateRangeSubsetError(string token)
        => new(
            Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
            $"RANGESUBSET field '{token}' duplicates an already selected band.",
            Wcs20Utilities.Parameters.RangeSubset);

    private static bool TryParseBandField(string field, int bandCount, out int band)
    {
        band = 0;
        var trimmed = field.Trim();
        if (!trimmed.StartsWith("band", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(trimmed.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out band))
        {
            return false;
        }

        return band >= 1 && band <= bandCount;
    }

    private static WcsParameterError CreateRangeSubsetError(string token)
        => new(
            Wcs20Utilities.ExceptionCodes.NoSuchField,
            $"RANGESUBSET field '{token}' is not a valid coverage band. Use band1..bandN.",
            Wcs20Utilities.Parameters.RangeSubset);
}
