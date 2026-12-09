// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A layer is served in its service's SRID, so a source in another SRID is transformed into it. Outside a CRS's
// area of use the transform still returns numbers, but distorted ones (Hawaii lands 24 million feet from New York
// State Plane), so such a source is refused instead of published with coordinates no one can use.
internal sealed partial class PostgreSqlLayerPublishingService
{
    // Absorbs the rounding of published area-of-use bounds, a few hundred metres at most.
    private const double AreaOfUseToleranceDegrees = 0.01;

    private const double FullTurnDegrees = 360.0;

    private const double HalfTurnDegrees = 180.0;

    private const string UndefinedFunctionSqlState = "42883";

    internal readonly record struct CrsAreaOfUse(double West, double South, double East, double North)
    {
        public bool Covers(double west, double south, double east, double north)
            => south >= South - AreaOfUseToleranceDegrees
                && north <= North + AreaOfUseToleranceDegrees
                && CoversLongitudes(west, east);

        // An area that crosses the antimeridian has its west bound east of its east bound; unwrapped past 180,
        // it covers a box either as given or shifted one turn east.
        // A source across the antimeridian reaches the check as a box spanning nearly all longitudes, which
        // only such an area can hold; its longitudes are not checked, its latitudes still are.
        private bool CoversLongitudes(double west, double east)
        {
            if (West > East && east - west > HalfTurnDegrees)
            {
                return true;
            }

            var unwrappedEast = West <= East ? East : East + FullTurnDegrees;
            return WithinLongitudes(west, east, unwrappedEast) || WithinLongitudes(west + FullTurnDegrees, east + FullTurnDegrees, unwrappedEast);
        }

        private bool WithinLongitudes(double west, double east, double unwrappedEast)
            => west >= West - AreaOfUseToleranceDegrees && east <= unwrappedEast + AreaOfUseToleranceDegrees;
    }

    // PostGIS 3.4 and later read the area of use from the PROJ database; an older PostGIS or a custom SRID
    // without an authority has none, and the transform is not checked.
    private static async Task<CrsAreaOfUse?> ReadAreaOfUseAsync(
        NpgsqlConnection connection,
        int srid,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ST_X(s.point_sw), ST_Y(s.point_sw), ST_X(s.point_ne), ST_Y(s.point_ne)
            FROM spatial_ref_sys r
            CROSS JOIN LATERAL postgis_srs(r.auth_name::text, r.auth_srid::text) s
            WHERE r.srid = @srid AND r.auth_name IS NOT NULL AND s.point_sw IS NOT NULL AND s.point_ne IS NOT NULL
            LIMIT 1;
            """;
        try
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@srid", srid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new CrsAreaOfUse(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3))
                : null;
        }
        catch (PostgresException ex) when (ex.SqlState == UndefinedFunctionSqlState)
        {
            return null;
        }
    }

    private static void RequireExtentWithinAreaOfUse(LayerExtentInsert? catalogExtent, CrsAreaOfUse? area, int targetSrid)
    {
        if (catalogExtent is not { } extent || area is not { } bounds
            || bounds.Covers(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY))
        {
            return;
        }

        var source = string.Create(
            CultureInfo.InvariantCulture,
            $"lon {extent.MinX:0.##} to {extent.MaxX:0.##}, lat {extent.MinY:0.##} to {extent.MaxY:0.##}");
        var defined = string.Create(
            CultureInfo.InvariantCulture,
            $"lon {bounds.West:0.##} to {bounds.East:0.##}, lat {bounds.South:0.##} to {bounds.North:0.##}");
        throw new LayerPublishingException(
            LayerPublishingErrorKind.Unprocessable,
            $"The data ({source}) is outside the area EPSG:{targetSrid} is defined for ({defined}), "
            + "so it would be served distorted. Publish it to a service in a CRS that covers it.");
    }
}
