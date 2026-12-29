// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Features.Admin;

internal static class AlertZoneGeometryParser
{
    private static readonly WKBReader _wkbReader = new();
    private static readonly GeometryWkbWriter _wkbWriter = new();

    public static bool TryParseWkt(
        string? wkt,
        int srid,
        IGeometryService geometryService,
        out byte[]? wkb,
        out string error)
    {
        if (string.IsNullOrWhiteSpace(wkt))
        {
            wkb = null;
            error = "Zone WKT geometry is required.";
            return false;
        }

        try
        {
            wkb = geometryService.ConvertWktToWkb(wkt, srid);
            if (wkb is null)
            {
                error = "Invalid WKT geometry.";
                return false;
            }

            Geometry geometry = _wkbReader.Read(wkb);
            geometry.SRID = srid;

            if (geometry is Polygon polygon)
            {
                geometry = new MultiPolygon(new[] { polygon }) { SRID = srid };
            }

            if (geometry is not MultiPolygon)
            {
                wkb = null;
                error = "Zone geometry must be Polygon or MultiPolygon.";
                return false;
            }

            wkb = _wkbWriter.Write(geometry);
            error = string.Empty;
            return true;
        }
        catch (ArgumentException ex)
        {
            wkb = null;
            error = ex.Message;
            return false;
        }
        catch (ParseException)
        {
            wkb = null;
            error = "Invalid WKT geometry.";
            return false;
        }
    }
}
