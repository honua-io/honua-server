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
    private static bool TryParseCoverageFormat(
        string? format,
        out RasterFormat rasterFormat,
        out string contentType)
    {
        rasterFormat = RasterFormat.TIFF;
        contentType = Wcs20Utilities.TiffContentType;

        if (string.IsNullOrWhiteSpace(format))
        {
            return true;
        }

        // Delegate set-membership to the shared kernel so format whitelisting
        // is consistent across protocols. The switch below still owns the
        // protocol-specific mapping from token -> RasterFormat enum + content
        // type, which is intentionally WCS-2.0-specific.
        if (!OgcParameterValidator.TryParseFormat(format, Wcs20Utilities.CoverageFormatsList, out var normalized, out _))
        {
            return false;
        }

        switch (normalized.ToLowerInvariant())
        {
            case "image/tiff":
            case "image/geotiff":
            case "tiff":
            case "tif":
                rasterFormat = RasterFormat.TIFF;
                contentType = Wcs20Utilities.TiffContentType;
                return true;
            case "image/png":
            case "png":
                rasterFormat = RasterFormat.PNG;
                contentType = Wcs20Utilities.PngContentType;
                return true;
            case "image/jpeg":
            case "jpg":
            case "jpeg":
                rasterFormat = RasterFormat.JPEG;
                contentType = Wcs20Utilities.JpegContentType;
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseCoverageIds(
        IQueryCollection query,
        out WcsCoverageIdentifier[] coverageIds,
        out WcsParameterError error)
    {
        coverageIds = [];
        error = default;

        var values = GetQueryValues(query, Wcs20Utilities.Parameters.CoverageId);
        if (values.Count == 0)
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.MissingParameterValue,
                "COVERAGEID is required.",
                Wcs20Utilities.Parameters.CoverageId);
            return false;
        }

        var (parsed, parseError) = ParseCoverageIdTokens(values);
        if (parseError is { } failed)
        {
            error = failed;
            return false;
        }

        coverageIds = parsed;
        return true;
    }

    private static bool TryParseCoverageId(string token, out WcsCoverageIdentifier coverageId)
    {
        const string CoveragePrefix = "coverage_";

        coverageId = default;
        var value = token.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var layerIdCandidate = value;
        if (layerIdCandidate.StartsWith(CoveragePrefix, StringComparison.OrdinalIgnoreCase))
        {
            layerIdCandidate = layerIdCandidate[CoveragePrefix.Length..];
        }

        if (int.TryParse(layerIdCandidate, NumberStyles.None, CultureInfo.InvariantCulture, out var layerId) &&
            layerId >= 0)
        {
            coverageId = new WcsCoverageIdentifier(value, layerId);
            return true;
        }

        if (IsValidCoverageIdentifier(value))
        {
            coverageId = new WcsCoverageIdentifier(value, null);
            return true;
        }

        return false;
    }

    private static bool IsValidCoverageIdentifier(string value)
    {
        try
        {
            XmlConvert.VerifyNCName(value);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static IResult CreateGetCoverageParameterError(WcsParameterError error)
        => error.ExceptionCode is Wcs20Utilities.ExceptionCodes.InvalidAxisLabel
            or Wcs20Utilities.ExceptionCodes.ScaleAxisUndefined
            or Wcs20Utilities.ExceptionCodes.InvalidSubsetting
            or Wcs20Utilities.ExceptionCodes.NoSuchField
            ? Wcs20ErrorResults.CreateNotFound(error.ExceptionCode, error.Detail, error.Locator)
            : Wcs20ErrorResults.CreateBadRequest(error.ExceptionCode, error.Detail, error.Locator);

    private static string FormatCoverageId(int layerId)
        => string.Concat("coverage_", layerId.ToString(CultureInfo.InvariantCulture));

    private static bool TryParseSections(string? value, out IReadOnlySet<string>? sections, out string? error)
    {
        sections = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var parsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in SplitCsv(value))
        {
            if (string.Equals(section, "All", StringComparison.OrdinalIgnoreCase))
            {
                sections = null;
                return true;
            }

            if (!IsKnownSection(section))
            {
                error = $"Unsupported capabilities section '{section}'.";
                return false;
            }

            parsed.Add(section);
        }

        sections = parsed;
        return true;
    }

    private static bool IsKnownSection(string section)
        => string.Equals(section, "ServiceIdentification", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(section, "ServiceProvider", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(section, "OperationsMetadata", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(section, "ServiceMetadata", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(section, "Contents", StringComparison.OrdinalIgnoreCase);

    private static bool IncludesSection(IReadOnlySet<string>? sections, string section)
        => sections is null || sections.Contains(section);

    private static bool TryResolveExtent(RasterInfo raster, out RasterExtent extent)
    {
        if (raster.Extent.HasValue)
        {
            extent = raster.Extent.Value;
            return true;
        }

        var geoTransform = raster.GeoTransform;
        if (geoTransform is { Length: >= 6 } &&
            raster.Width > 0 &&
            raster.Height > 0)
        {
            var x0 = geoTransform[0];
            var y0 = geoTransform[3];
            var x1 = geoTransform[0] + geoTransform[1] * raster.Width + geoTransform[2] * raster.Height;
            var y1 = geoTransform[3] + geoTransform[4] * raster.Width + geoTransform[5] * raster.Height;
            extent = new RasterExtent
            {
                XMin = Math.Min(x0, x1),
                YMin = Math.Min(y0, y1),
                XMax = Math.Max(x0, x1),
                YMax = Math.Max(y0, y1),
                Srid = raster.Srid
            };
            return true;
        }

        extent = default;
        return false;
    }

    private static bool TryResolveGridVectors(
        RasterInfo raster,
        RasterExtent extent,
        out Coordinate origin,
        out Coordinate xVector,
        out Coordinate yVector)
    {
        var geoTransform = raster.GeoTransform;
        if (geoTransform is { Length: >= 6 })
        {
            xVector = new Coordinate(geoTransform[1], geoTransform[4]);
            yVector = new Coordinate(geoTransform[2], geoTransform[5]);
            // GDAL transforms locate the pixel corner; GML grid coordinates locate
            // the sample center. Include both vectors for rotated grids.
            origin = new Coordinate(
                geoTransform[0] + (xVector.X + yVector.X) / 2,
                geoTransform[3] + (xVector.Y + yVector.Y) / 2);
            return true;
        }

        if (raster.Width <= 0 || raster.Height <= 0)
        {
            origin = new Coordinate();
            xVector = new Coordinate();
            yVector = new Coordinate();
            return false;
        }

        xVector = new Coordinate((extent.XMax - extent.XMin) / raster.Width, 0);
        yVector = new Coordinate(0, -((extent.YMax - extent.YMin) / raster.Height));
        origin = new Coordinate(extent.XMin + xVector.X / 2, extent.YMax + yVector.Y / 2);
        return true;
    }
}
