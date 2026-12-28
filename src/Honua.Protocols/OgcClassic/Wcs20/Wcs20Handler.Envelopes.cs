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
    internal static bool TryParseBboxEnvelope(
        string bbox,
        CrsDefinition subsettingCrs,
        out Envelope envelope,
        out WcsParameterError error)
    {
        envelope = default!;
        error = default;

        // Use the shared parameter kernel for tokenisation/coercion so all
        // protocols share one bbox parser. WCS 2.0 rejects the 3D form and
        // does not honour a trailing CRS suffix (CRS comes from SUBSETTINGCRS
        // / BBOXCRS), so enforce those constraints after the shared parse.
        if (!OgcParameterValidator.TryParseBbox(bbox, out var parsed, out _))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                "BBOX must use xmin,ymin,xmax,ymax syntax.",
                Wcs20Utilities.Parameters.BBox);
            return false;
        }

        if (parsed.Is3D || parsed.CrsToken is not null)
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                "BBOX must use xmin,ymin,xmax,ymax syntax.",
                Wcs20Utilities.Parameters.BBox);
            return false;
        }

        return TryCreateEnvelope(
            parsed.MinX,
            parsed.MinY,
            parsed.MaxX,
            parsed.MaxY,
            subsettingCrs,
            subsettingCrs.AxisOrder,
            allowEqualBounds: false,
            Wcs20Utilities.Parameters.BBox,
            out envelope,
            out error);
    }

    private static bool TryCreateEnvelope(
        double minX,
        double minY,
        double maxX,
        double maxY,
        CrsDefinition crs,
        AxisOrder axisOrder,
        bool allowEqualBounds,
        string locator,
        out Envelope envelope,
        out WcsParameterError error)
    {
        envelope = default!;
        error = default;

        if (allowEqualBounds && (Math.Abs(minX - maxX) <= 1e-12 || Math.Abs(minY - maxY) <= 1e-12))
        {
            var resolvedMinX = axisOrder == AxisOrder.NorthEast ? minY : minX;
            var resolvedMinY = axisOrder == AxisOrder.NorthEast ? minX : minY;
            var resolvedMaxX = axisOrder == AxisOrder.NorthEast ? maxY : maxX;
            var resolvedMaxY = axisOrder == AxisOrder.NorthEast ? maxX : maxY;

            if (!RasterParsingHelpers.IsValidCoordinate(resolvedMinX) ||
                !RasterParsingHelpers.IsValidCoordinate(resolvedMinY) ||
                !RasterParsingHelpers.IsValidCoordinate(resolvedMaxX) ||
                !RasterParsingHelpers.IsValidCoordinate(resolvedMaxY) ||
                resolvedMinX > resolvedMaxX ||
                resolvedMinY > resolvedMaxY ||
                (crs.IsGeographic &&
                 (resolvedMinX < -180.0 || resolvedMaxX > 180.0 ||
                  resolvedMinY < -90.0 || resolvedMaxY > 90.0)))
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                    "Spatial subset coordinates are invalid for the selected CRS.",
                    locator);
                return false;
            }

            envelope = new Envelope(resolvedMinX, resolvedMaxX, resolvedMinY, resolvedMaxY);
            return true;
        }

        var bbox = string.Join(
            ',',
            FormatDouble(minX),
            FormatDouble(minY),
            FormatDouble(maxX),
            FormatDouble(maxY));

        if (!RasterParsingHelpers.TryParseBoundingBox(
                bbox,
                axisOrder,
                crs.IsGeographic,
                out var parsedMinX,
                out var parsedMinY,
                out var parsedMaxX,
                out var parsedMaxY))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                "Spatial subset coordinates are invalid for the selected CRS.",
                locator);
            return false;
        }

        envelope = new Envelope(parsedMinX, parsedMaxX, parsedMinY, parsedMaxY);
        return true;
    }

    private static RasterClipRegion CreateClipRegion(Envelope envelope, int srid)
    {
        var geometry = new GeometryFactory().ToGeometry(envelope);
        var writer = new GeometryWkbWriter();
        return new RasterClipRegion
        {
            Geometry = writer.Write(geometry),
            Srid = srid
        };
    }

    private static RasterExtent CreateRasterExtent(Envelope envelope, int srid)
        => new()
        {
            XMin = envelope.MinX,
            YMin = envelope.MinY,
            XMax = envelope.MaxX,
            YMax = envelope.MaxY,
            Srid = srid,
        };
}
