// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private string? TryBuildPointEnvelopeFilter(FeatureQuery query, SqlBuilder sql, string geometryColumn)
    {
        var filter = query.SpatialFilter!.Value;
        if (CanUseExactPointEnvelope(query, filter))
        {
            var bounds = BindEnvelope(filter, sql);
            return bounds.Intersects(geometryColumn, bounds.MakeEnvelope(_storageSrid), _storageSrid);
        }

        if (sql.IsFeaturePage && IsNativePointEnvelope(query, filter) &&
            CreateViewportParameter(filter) is { } viewport)
        {
            return $"ST_Intersects({geometryColumn}, {sql.AddParameter(viewport)}::geometry)";
        }

        return null;
    }

    private bool IsNativePointEnvelope(FeatureQuery query, SpatialFilter filter) =>
        IsPointEnvelope(query, filter, _storageSrid);

    private bool IsPointEnvelope(FeatureQuery query, SpatialFilter filter, int filterSrid) =>
        filter.SpatialRelationship == SpatialRelationship.Intersects &&
        filter.IsSimpleEnvelope && !filter.AntimeridianSplit && !query.IncludeNullGeometry &&
        (filter.Srid ?? _advertisedSrid) == filterSrid && query.SpatialFilterDatumTransformation is null &&
        _mapping.IsSourceBacked && _resource.ReadGeometryType() == MetadataV2GeometryType.Point;

    private bool CanUseExactPointEnvelope(FeatureQuery query, SpatialFilter filter, int axisDivisor = 32) =>
        IsNativePointEnvelope(query, filter) &&
        _resource.ReadSrid() == _storageSrid && _resource.ReadBbox() is { } extent &&
        IsSelectivePointSpan((filter.EnvelopeMinX, filter.EnvelopeMaxX), (extent.West, extent.East), axisDivisor) &&
        IsSelectivePointSpan((filter.EnvelopeMinY, filter.EnvelopeMaxY), (extent.South, extent.North), axisDivisor);

    // Coordinate rechecks help small windows but can cost more on dense regional scans.
    // Limit both axes to 1/32 of the layer, at most 1/1024 of its bounding area.
    // Published bounds only choose the predicate. Both predicates test each row.
    private static bool IsSelectivePointSpan((double? Min, double? Max) bounds, (double Min, double Max) extent, int axisDivisor)
    {
        if (bounds is not (double min, double max))
        {
            return false;
        }

        var span = max - min;
        var extentSpan = extent.Max - extent.Min;
        return double.IsFinite(extentSpan) && span > 0 && span <= extentSpan / axisDivisor;
    }

    private static PointEnvelopeSql BindEnvelope(SpatialFilter filter, SqlBuilder sql) =>
        new((sql.AddParameter(filter.EnvelopeMinX!.Value), sql.AddParameter(filter.EnvelopeMinY!.Value)),
            (sql.AddParameter(filter.EnvelopeMaxX!.Value), sql.AddParameter(filter.EnvelopeMaxY!.Value)));

    private sealed record ViewportParameter(string Hex);

    // A generic plan can rebuild ST_MakeEnvelope for every row it rechecks. Bind one
    // geometry instead. Unlike a scalar subquery this keeps the bounds visible to
    // PostGIS selectivity estimates when PostgreSQL chooses a custom plan.
    private ViewportParameter? CreateViewportParameter(SpatialFilter filter)
    {
        if (_storageSrid <= 0 ||
            filter.EnvelopeMinX is not double west || filter.EnvelopeMaxX is not double east ||
            filter.EnvelopeMinY is not double south || filter.EnvelopeMaxY is not double north ||
            !double.IsFinite(east - west) || !double.IsFinite(north - south) || west >= east || south >= north)
        {
            return null;
        }

        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(_storageSrid);
        var polygon = factory.ToGeometry(new NetTopologySuite.Geometries.Envelope(west, east, south, north));
        var writer = new NetTopologySuite.IO.WKBWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: true);
        return new ViewportParameter(Convert.ToHexString(writer.Write(polygon)));
    }
}
