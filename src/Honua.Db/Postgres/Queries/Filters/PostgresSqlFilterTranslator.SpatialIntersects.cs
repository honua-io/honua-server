// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using GeometryType = Honua.Core.Features.Catalog.Domain.GeometryType;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Queries.Filters;

internal partial class PostgresSqlFilterTranslator
{
    private const double MaxPolarLatitudeForBracketDegrees = 89.0;
    private const double MaxEdgeLongitudeSpanDegrees = 90.0;
    private const double MaxBracketMarginDegrees = 1.0;

    // ST_Buffer(..., 'quad_segs=2 join=round') approximates circular joins with an inscribed
    // octagon per quadrant (cos(pi/8) ~= 0.92388). Scaling the bulge bound by 1.15 ensures
    // both the outer and inner buffers strictly bracket the true Minkowski offset at corners.
    private const double RoundJoinMarginFactor = 1.15;

    // Multiplier on the sampled spherical-arc deviation covering peaks between samples,
    // plus a linear allowance for WGS84 ellipsoidal flattening (~0.00335) and rounding slack.
    private const double SampledBulgeSafetyFactor = 1.5;
    private const double EllipsoidalFlatteningAllowance = 0.005;
    private const double MinimumBulgeSlackDegrees = 1e-6;

    private static readonly double[] ArcSampleFractions = [0.1, 0.25, 0.5, 0.75, 0.9];

    private bool TryTranslateBracketedGeodesicIntersects(
        SpatialPredicate spatial,
        FilterTranslationContext context,
        out string sql)
    {
        sql = string.Empty;
        // Restrict the planar-buffer bracket strictly to point/multipoint layers.
        // Stored lines and polygons can curve along great circles or cross the antimeridian
        // even when their planar bounding box misses the expanded filter polygon.
        if (context.Wkid != SpatialReference.WGS84.Wkid ||
            context.GeometryType is not (GeometryType.Point or GeometryType.MultiPoint))
        {
            return false;
        }

        var operands = ExtractIntersectsOperands(spatial);
        if (operands is not var (property, literal) ||
            literal.Srid != SpatialReference.WGS84.Wkid ||
            !TryComputeGeodesicBufferMarginDegrees(literal.Wkb, out var marginDegrees))
        {
            return false;
        }

        var columnGeom = TranslateGeometryExpression(property, context);
        var wkbParam = AddParameter(literal.Wkb);
        var sridParam = AddParameter(literal.Srid);
        var marginParam = AddParameter(marginDegrees);

        // Scalar subqueries let PostgreSQL compute the filter geometry, its outer/inner planar
        // buffers, and the geography cast once as InitPlans instead of once per scanned row.
        // Planar ST_Covers(inner, geom) and ST_Intersects(outer, geom) use GEOS prepared
        // geometry, falling back to exact spherical ST_Intersects only in the boundary sliver.
        var filterGeom = $"ST_GeomFromWKB({wkbParam}, {sridParam})";
        var bufferOptions = "'quad_segs=2 join=round'";
        var outerEnvelope = $"(SELECT ST_Expand({filterGeom}, {marginParam}))";
        var innerPolygon = $"(SELECT ST_Buffer({filterGeom}, -{marginParam}, {bufferOptions}))";
        var outerPolygon = $"(SELECT ST_Buffer({filterGeom}, {marginParam}, {bufferOptions}))";
        var geographyFilter = $"(SELECT {filterGeom}::geography)";

        sql =
            $"({columnGeom} && {outerEnvelope} AND (" +
            $"ST_Covers({innerPolygon}, {columnGeom}) OR (" +
            $"ST_Intersects({outerPolygon}, {columnGeom}) AND " +
            $"ST_Intersects(({columnGeom})::geography, {geographyFilter}))))";
        return true;
    }

    private string TranslateGeodesicIntersectsFallback(SpatialPredicate spatial, FilterTranslationContext context)
    {
        var geographyLeft = TranslateGeographyExpression(spatial.Left, context);
        var geographyRight = TranslateGeographyExpression(spatial.Right, context);

        // On non-point layers (where planar prefilters are unsafe for curved or antimeridian
        // stored edges), wrapping a constant geometry literal in a scalar subquery forces an
        // InitPlan so PostgreSQL caches the spherical tree across rows instead of rebuilding it.
        if (context.GeometryType is not (GeometryType.Point or GeometryType.MultiPoint))
        {
            if (spatial.Right is GeometryLiteral)
            {
                geographyRight = $"(SELECT {geographyRight})";
            }
            else if (spatial.Left is GeometryLiteral)
            {
                geographyLeft = $"(SELECT {geographyLeft})";
            }
        }

        return $"ST_Intersects({geographyLeft}, {geographyRight})";
    }

    private static (PropertyReference Property, GeometryLiteral Literal)? ExtractIntersectsOperands(SpatialPredicate spatial)
        => spatial switch
        {
            { Left: PropertyReference leftProp, Right: GeometryLiteral rightLit } => (leftProp, rightLit),
            { Right: PropertyReference rightProp, Left: GeometryLiteral leftLit } => (rightProp, leftLit),
            _ => null
        };

    internal static bool TryComputeGeodesicBufferMarginDegrees(byte[] wkb, out double marginDegrees)
    {
        marginDegrees = 0;
        if (wkb.Length == 0)
        {
            return false;
        }

        NtsGeometry geometry;
        try
        {
            geometry = FilterParserGeometryGuard.ParseWkbGeometry(wkb, "Spatial filter geometry");
            if (geometry is not (Polygon or MultiPolygon) || geometry.IsEmpty || !geometry.IsValid)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is ParseException or ArgumentException or TopologyException)
        {
            return false;
        }

        double maxBulge = 0;
        if (!TryAccumulateGeometryBulge(geometry, ref maxBulge))
        {
            return false;
        }

        var margin = maxBulge * RoundJoinMarginFactor;
        if (!double.IsFinite(margin) || margin <= 0 || margin > MaxBracketMarginDegrees)
        {
            return false;
        }

        var envelope = geometry.EnvelopeInternal;
        if (envelope.MinX - margin <= -180.0 ||
            envelope.MaxX + margin >= 180.0 ||
            envelope.MinY - margin <= -90.0 ||
            envelope.MaxY + margin >= 90.0)
        {
            return false;
        }

        marginDegrees = margin;
        return true;
    }

    private static bool TryAccumulateGeometryBulge(NtsGeometry geometry, ref double maxBulge)
    {
        switch (geometry)
        {
            case Polygon polygon:
                return TryAccumulatePolygonBulge(polygon, ref maxBulge);
            case MultiPolygon multiPolygon:
                for (var i = 0; i < multiPolygon.NumGeometries; i++)
                {
                    if (multiPolygon.GetGeometryN(i) is not Polygon part || !TryAccumulatePolygonBulge(part, ref maxBulge))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    private static bool TryAccumulatePolygonBulge(Polygon polygon, ref double maxBulge)
    {
        if (!TryAccumulateRingBulge(polygon.ExteriorRing.Coordinates, ref maxBulge))
        {
            return false;
        }

        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            if (!TryAccumulateRingBulge(polygon.GetInteriorRingN(i).Coordinates, ref maxBulge))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryAccumulateRingBulge(Coordinate[] coordinates, ref double maxBulge)
    {
        if (coordinates.Length < 4)
        {
            return false;
        }

        for (var i = 0; i < coordinates.Length; i++)
        {
            var current = coordinates[i];
            if (!double.IsFinite(current.X) || !double.IsFinite(current.Y) ||
                Math.Abs(current.X) > 180.0 || Math.Abs(current.Y) >= MaxPolarLatitudeForBracketDegrees)
            {
                return false;
            }

            if (i == 0)
            {
                continue;
            }

            var previous = coordinates[i - 1];
            if (Math.Abs(current.X - previous.X) >= MaxEdgeLongitudeSpanDegrees)
            {
                return false;
            }

            if (!TryComputeEdgeBulgeDegrees(previous, current, out var edgeBulge))
            {
                return false;
            }

            if (edgeBulge > maxBulge)
            {
                maxBulge = edgeBulge;
            }
        }

        return true;
    }

    private static bool TryComputeEdgeBulgeDegrees(Coordinate start, Coordinate end, out double bulgeDegrees)
    {
        bulgeDegrees = 0;
        var a = ToUnitVector(start.X, start.Y);
        var b = ToUnitVector(end.X, end.Y);
        var dot = Math.Clamp((a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z), -1.0, 1.0);
        var omega = Math.Acos(dot);
        if (omega < 1e-12)
        {
            bulgeDegrees = MinimumBulgeSlackDegrees;
            return true;
        }

        var sinOmega = Math.Sin(omega);
        if (Math.Abs(sinOmega) < 1e-12)
        {
            return false;
        }

        double maxDistance = 0;
        foreach (var t in ArcSampleFractions)
        {
            var wa = Math.Sin((1.0 - t) * omega) / sinOmega;
            var wb = Math.Sin(t * omega) / sinOmega;
            var vx = (wa * a.X) + (wb * b.X);
            var vy = (wa * a.Y) + (wb * b.Y);
            var vz = (wa * a.Z) + (wb * b.Z);

            var lat = Math.Asin(Math.Clamp(vz, -1.0, 1.0)) * (180.0 / Math.PI);
            var lon = Math.Atan2(vy, vx) * (180.0 / Math.PI);
            var distance = DistanceToSegmentDegrees((lon, lat), start, end);
            if (distance > maxDistance)
            {
                maxDistance = distance;
            }
        }

        var chordDegrees = Math.Sqrt(((end.X - start.X) * (end.X - start.X)) + ((end.Y - start.Y) * (end.Y - start.Y)));
        bulgeDegrees = (SampledBulgeSafetyFactor * maxDistance) + (EllipsoidalFlatteningAllowance * chordDegrees) + MinimumBulgeSlackDegrees;
        return double.IsFinite(bulgeDegrees);
    }

    private static double DistanceToSegmentDegrees((double X, double Y) point, Coordinate start, Coordinate end)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var lengthSquared = (dx * dx) + (dy * dy);
        if (lengthSquared == 0)
        {
            return Math.Sqrt(((point.X - start.X) * (point.X - start.X)) + ((point.Y - start.Y) * (point.Y - start.Y)));
        }

        var t = Math.Clamp((((point.X - start.X) * dx) + ((point.Y - start.Y) * dy)) / lengthSquared, 0.0, 1.0);
        var cx = start.X + (t * dx);
        var cy = start.Y + (t * dy);
        return Math.Sqrt(((point.X - cx) * (point.X - cx)) + ((point.Y - cy) * (point.Y - cy)));
    }

    private static (double X, double Y, double Z) ToUnitVector(double lonDegrees, double latDegrees)
    {
        var lon = lonDegrees * (Math.PI / 180.0);
        var lat = latDegrees * (Math.PI / 180.0);
        var cosLat = Math.Cos(lat);
        return (cosLat * Math.Cos(lon), cosLat * Math.Sin(lon), Math.Sin(lat));
    }
}
