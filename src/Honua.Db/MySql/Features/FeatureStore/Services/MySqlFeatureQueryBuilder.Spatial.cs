// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.MySql;
using Honua.Db.MySql.Features.Infrastructure;

namespace Honua.Db.MySql.Features.FeatureStore.Services;

internal sealed partial class MySqlFeatureQueryBuilder
{
    private void AppendSpatialFilter(
        StringBuilder sb,
        MySqlLayerMapping mapping,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (query.SpatialFilter is not { } filter)
        {
            return;
        }

        if (filter.Srid.HasValue
            && filter.Srid.Value > 0
            && SpatialReferenceExtensions.NormalizeWebMercatorSrid(filter.Srid.Value)
                != SpatialReferenceExtensions.NormalizeWebMercatorSrid(mapping.Srid))
        {
            throw MySqlUnsupportedFeature.Create(
                $"Cross-SRID spatial filters are not supported by the MySQL/MariaDB provider " +
                $"(layer SRID is {mapping.Srid}, filter SRID is {filter.Srid.Value}). " +
                $"Pre-project filter geometries to the layer SRID before querying.");
        }

        if (filter.SpatialRelationship == SpatialRelationship.NearestNeighbor)
        {
            throw MySqlUnsupportedFeature.Create(
                "Nearest-neighbor (KNN) spatial queries are not supported by the MySQL/MariaDB provider. " +
                "Check FeatureProviderCapabilities.SupportsNearestNeighbor before invoking.");
        }

        var geomCol = mapping.QuotedGeometryColumn;
        var filterGeom = AppendFilterGeometryParam(filter, mapping, _engineFlavor, ref paramIndex, parameters);

        var clause = filter.SpatialRelationship switch
        {
            // Envelope-only windowing path, mirroring the Postgres builder's
            // CanUseEnvelopeOnlyPointIntersects: a viewport/tile bbox filter explicitly marked
            // AllowEnvelopeOnly by the adapter may use the envelope predicate for point layers
            // (MBR-vs-point IS the exact envelope-window semantic for points). This matters
            // beyond performance on MySQL: geographic SRSes (e.g. EPSG:4326) interpret polygon
            // edges as geodesics and reject pole-touching whole-hemisphere envelope rings as
            // invalid (ST_IsValid = 0), so ST_Intersects against a zoom-0 tile envelope silently
            // matches zero rows while MBRIntersects windows correctly.
            SpatialRelationship.Intersects when CanUseEnvelopeOnlyPointIntersects(query, mapping, filter) =>
                $"MBRIntersects({geomCol}, {filterGeom})",
            SpatialRelationship.Intersects when IsGeographicEnvelopeOnMySql(mapping, filter) =>
                $"MBRIntersects({geomCol}, {filterGeom}) AND ST_Intersects(ST_SRID({geomCol}, 0), ST_SRID({filterGeom}, 0))",
            // MBRIntersects is index-eligible (uses SPATIAL index when available); ST_Intersects
            // refines the candidates to exact intersection. MySQL/MariaDB plan this combo well.
            SpatialRelationship.Intersects =>
                $"MBRIntersects({geomCol}, {filterGeom}) AND ST_Intersects({geomCol}, {filterGeom})",
            SpatialRelationship.EnvelopeIntersects =>
                $"MBRIntersects({geomCol}, {filterGeom})",
            // GSR semantics: esriSpatialRelWithin = filter geometry is within feature geometry.
            // MySQL/MariaDB: ST_Within(filter, feature) = filter is within feature.
            SpatialRelationship.Within =>
                $"ST_Within({filterGeom}, {geomCol})",
            // GSR semantics: esriSpatialRelContains = filter geometry contains feature geometry.
            // MySQL/MariaDB: ST_Contains(filter, feature) = filter contains feature.
            SpatialRelationship.Contains =>
                $"ST_Contains({filterGeom}, {geomCol})",
            SpatialRelationship.Crosses =>
                $"ST_Crosses({geomCol}, {filterGeom})",
            SpatialRelationship.Touches =>
                $"ST_Touches({geomCol}, {filterGeom})",
            SpatialRelationship.Overlaps =>
                $"ST_Overlaps({geomCol}, {filterGeom})",
            SpatialRelationship.Disjoint =>
                $"ST_Disjoint({geomCol}, {filterGeom})",
            SpatialRelationship.Equals =>
                $"ST_Equals({geomCol}, {filterGeom})",
            SpatialRelationship.WithinDistance when filter.Distance.HasValue =>
                BuildDistanceClause(geomCol, filterGeom, filter, mapping, withinDistance: true, _engineFlavor, ref paramIndex, parameters),
            SpatialRelationship.BeyondDistance when filter.Distance.HasValue =>
                BuildDistanceClause(geomCol, filterGeom, filter, mapping, withinDistance: false, _engineFlavor, ref paramIndex, parameters),
            _ => throw MySqlUnsupportedFeature.Create(
                $"Spatial relationship '{filter.SpatialRelationship}' is not supported by the MySQL/MariaDB provider.")
        };

        sb.Append(CultureInfo.InvariantCulture, $" AND {clause}");
    }

    private static bool CanUseEnvelopeOnlyPointIntersects(
        FeatureQuery query,
        MySqlLayerMapping mapping,
        SpatialFilter filter)
        => filter.IsSimpleEnvelope
           && filter.AllowEnvelopeOnly
           && mapping.GeometryType == GeometryType.Point
           && !query.IncludeNullGeometry;

    // A bounding box has straight parallels for edges, but MySQL joins the vertices of a
    // geographic polygon by geodesics, which bow towards the pole across a wide box. The exact
    // test therefore runs on planar coordinates; the MBR prefilter still uses the index.
    // MariaDB is planar for every SRID.
    private bool IsGeographicEnvelopeOnMySql(MySqlLayerMapping mapping, SpatialFilter filter)
        => filter.IsSimpleEnvelope && UseGeographicAxes(mapping);

    private static string AppendFilterGeometryParam(
        SpatialFilter filter,
        MySqlLayerMapping mapping,
        MySqlEngineFlavor engineFlavor,
        ref int paramIndex,
        List<object> parameters)
    {
        // MySQL/MariaDB's GIS types are 2D-only: ST_GeomFromWKB has no Z/M-flavor translation and
        // documents canonical X/Y WKB. WkbSridNormalizer preserves whatever dimension flags the
        // input carries byte-for-byte (it only strips the SRID word), so a Z/M-dimensioned filter
        // would otherwise bind a type word MySQL cannot parse. Reject explicitly instead of
        // silently dropping the extra ordinates or binding malformed WKB.
        if (WkbSridNormalizer.HasZOrMOrdinates(filter.Geometry))
        {
            throw MySqlUnsupportedFeature.Create(
                "Z/M-dimensioned spatial filter geometries are not supported by the MySQL/MariaDB " +
                "provider. MySQL/MariaDB GIS types are 2D-only; pre-flatten the filter geometry to " +
                "X/Y before querying.");
        }

        var wkbParam = $"@p{paramIndex++}";
        parameters.Add(FilterGeometryWkb(filter, mapping, engineFlavor));

        // ST_GeomFromWKB parses canonical X/Y WKB and tags the result with the layer SRID so
        // MySQL's spatial functions reject mismatched references at evaluation time. On MySQL
        // the 'axis-order=long-lat' option keeps geographic SRSes (e.g. EPSG:4326) lon-lat
        // even though the SRS metadata declares latitude-first; MariaDB ignores SRS axis
        // order and is always WKB-natural.
        return MySqlSpatialSql.GeomFromWkb(wkbParam, mapping.Srid, engineFlavor);
    }

    private static byte[] FilterGeometryWkb(
        SpatialFilter filter,
        MySqlLayerMapping mapping,
        MySqlEngineFlavor engineFlavor)
    {
        if (engineFlavor == MySqlEngineFlavor.Mysql
            && filter.IsSimpleEnvelope
            && filter is { EnvelopeMinX: { } minX, EnvelopeMinY: { } minY, EnvelopeMaxX: { } maxX, EnvelopeMaxY: { } maxY }
            && GeographicSridClassifier.IsGeographicSrid(mapping.Srid))
        {
            var envelope = BoundingBox.Create(minX, minY, maxX, maxY);
            if (MySqlGeographicEnvelope.NeedsSplit(envelope))
            {
                return MySqlGeographicEnvelope.SplitAtCentreMeridian(envelope);
            }
        }

        return WkbSridNormalizer.RemoveEmbeddedSrid(filter.Geometry);
    }

    private static string BuildDistanceClause(
        string geomCol,
        string filterGeom,
        SpatialFilter filter,
        MySqlLayerMapping mapping,
        bool withinDistance,
        MySqlEngineFlavor engineFlavor,
        ref int paramIndex,
        List<object> parameters)
    {
        // Distance queries require Point-typed layers. Polygon or line distance would
        // silently degrade to a centroid, and MySQL geographic ST_Distance before 8.0.18
        // only accepts points.
        if (mapping.GeometryType is not GeometryType.Point and not GeometryType.MultiPoint)
        {
            throw MySqlUnsupportedFeature.Create(
                $"Distance spatial filters are only supported for point layers in the MySQL/MariaDB provider " +
                $"(layer geometry is {mapping.GeometryType}). ST_Distance_Sphere expects point geometries.");
        }

        // Projected SRSes raise ER_INVALID_GIS_DATA. Other geographic SRSes are not the
        // WGS 84 ellipsoid ST_Distance uses for EPSG:4326. SRID 0 stays allowed: it has
        // no ellipsoid, so the sphere fallback treats X/Y as longitude/latitude.
        if (!MySqlSpatialSql.IsDistanceSphereCompatibleSrid(mapping.Srid))
        {
            throw MySqlUnsupportedFeature.Create(
                $"Distance spatial filters require the layer SRID to be EPSG:4326 or SRID 0 in the MySQL/MariaDB provider " +
                $"(layer SRID is {mapping.Srid}). ST_Distance_Sphere is documented as a WGS84 spherical approximation; " +
                $"pre-project the layer to EPSG:4326 before issuing distance filters.");
        }

        var distanceMeters = ConvertDistanceToMeters(filter.Distance!.Value, filter.DistanceUnit);
        var distanceParam = $"@p{paramIndex++}";
        parameters.Add(distanceMeters);

        var op = withinDistance ? "<=" : ">";
        return $"{MySqlSpatialSql.GeodesicDistance(geomCol, filterGeom, mapping.Srid, engineFlavor)} {op} {distanceParam}";
    }

    private static double ConvertDistanceToMeters(double distance, DistanceUnit unit)
        => DistanceConversions.ToMeters(distance, unit);
}
