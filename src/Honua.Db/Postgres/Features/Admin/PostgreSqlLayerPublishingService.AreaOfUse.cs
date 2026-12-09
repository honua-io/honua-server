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

    private const string UndefinedFunctionSqlState = "42883";

    internal readonly record struct LonLatBox
    {
        public required double West { get; init; }

        public required double South { get; init; }

        public required double East { get; init; }

        public required double North { get; init; }

        public string Describe()
            => string.Create(CultureInfo.InvariantCulture, $"lon {West:0.##} to {East:0.##}, lat {South:0.##} to {North:0.##}");
    }

    internal readonly record struct CrsAreaOfUse(int Srid, LonLatBox Bounds)
    {
        public bool CrossesAntimeridian => Bounds.West > Bounds.East;

        public bool Covers(LonLatBox data)
            => data.South >= Bounds.South - AreaOfUseToleranceDegrees
                && data.North <= Bounds.North + AreaOfUseToleranceDegrees
                && CoversLongitudes(data);

        // An area that crosses the antimeridian has its west bound east of its east bound; unwrapped past 180,
        // it covers a box either as given or shifted one turn east.
        private bool CoversLongitudes(LonLatBox data)
        {
            var unwrappedEast = CrossesAntimeridian ? Bounds.East + FullTurnDegrees : Bounds.East;
            return WithinLongitudes(data.West, data.East, unwrappedEast)
                || WithinLongitudes(data.West + FullTurnDegrees, data.East + FullTurnDegrees, unwrappedEast);
        }

        private bool WithinLongitudes(double west, double east, double unwrappedEast)
            => west >= Bounds.West - AreaOfUseToleranceDegrees && east <= unwrappedEast + AreaOfUseToleranceDegrees;
    }

    // The source a layer is copied from, measured inside the publishing transaction.
    internal sealed record AreaOfUseScan(CrsAreaOfUse? Area, NpgsqlTransaction Transaction, int SourceSrid)
    {
        public (string Schema, string Table, string? GeometryColumn) Source { get; init; }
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
                ? new CrsAreaOfUse(srid, new LonLatBox
                {
                    West = reader.GetDouble(0),
                    South = reader.GetDouble(1),
                    East = reader.GetDouble(2),
                    North = reader.GetDouble(3)
                })
                : null;
        }
        catch (PostgresException ex) when (ex.SqlState == UndefinedFunctionSqlState)
        {
            return null;
        }
    }

    private static async Task RequireWithinAreaOfUseAsync(
        AreaOfUseScan scan,
        LayerExtentInsert? catalogExtent,
        CancellationToken cancellationToken)
    {
        if (scan.Area is not { } area || catalogExtent is not { } extent)
        {
            return;
        }

        var measured = new LonLatBox { West = extent.MinX, South = extent.MinY, East = extent.MaxX, North = extent.MaxY };
        if (area.Covers(measured) || await CoversWithShiftedLongitudesAsync(scan, measured, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        throw new LayerPublishingException(
            LayerPublishingErrorKind.Unprocessable,
            $"The data ({measured.Describe()}) is outside the area EPSG:{area.Srid} is defined for ({area.Bounds.Describe()}), "
            + "so it would be served distorted. Publish it to a service in a CRS that covers it.");
    }

    // Data on both sides of the antimeridian has a catalog extent spanning nearly all longitudes. For an area
    // that crosses the antimeridian the data is measured again with longitudes shifted to 0 to 360, where
    // data confined to the area's lobes is narrow and data anywhere else stays wide.
    private static async Task<bool> CoversWithShiftedLongitudesAsync(
        AreaOfUseScan scan,
        LonLatBox measured,
        CancellationToken cancellationToken)
    {
        if (scan.Area is not { CrossesAntimeridian: true } area || scan.Source.GeometryColumn is not { } geometryColumn)
        {
            return false;
        }

        var source = LayerExtentScan.Of(scan.Source.Schema, scan.Source.Table, geometryColumn);
        var shifted = await ReadShiftedLongitudesAsync(scan, source, cancellationToken).ConfigureAwait(false);
        return shifted is { } longitudes && area.Covers(measured with { West = longitudes.West, East = longitudes.East });
    }

    private static async Task<(double West, double East)?> ReadShiftedLongitudesAsync(
        AreaOfUseScan scan,
        LayerExtentScan source,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT ST_XMin(box), ST_XMax(box)
            FROM (
                SELECT ST_Extent(ST_ShiftLongitude(ST_Transform(
                    ST_SetSRID(ST_Envelope({source.QuotedGeometryColumn}::geometry),
                        COALESCE(NULLIF(ST_SRID({source.QuotedGeometryColumn}::geometry), 0), @sourceSrid)),
                    {CatalogExtentSrid}))) AS box
                FROM {source.QualifiedTable}
                WHERE {source.QuotedGeometryColumn} IS NOT NULL
            ) shifted;
            """;
        await using var command = new NpgsqlCommand(sql, scan.Transaction.Connection, scan.Transaction)
        {
            CommandTimeout = LayerExtentCommandTimeoutSeconds
        };
        command.Parameters.AddWithValue("@sourceSrid", scan.SourceSrid > 0 ? scan.SourceSrid : CatalogExtentSrid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !reader.IsDBNull(0)
            ? (reader.GetDouble(0), reader.GetDouble(1))
            : null;
    }
}
