// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private sealed class RasterPointWindow(SpatialFilter viewport, SpatialFilter search, Action<double, double> addPoint)
    {
        public SpatialFilter Search { get; } = search;

        public (double West, double East)? AcrossDateline { get; init; }

        public (NpgsqlPoint Point, Action<double, double>? Exterior) ResolvePoint(NpgsqlPoint point)
        {
            if (point.X >= viewport.EnvelopeMinX && point.X <= viewport.EnvelopeMaxX &&
                point.Y >= viewport.EnvelopeMinY && point.Y <= viewport.EnvelopeMaxY)
            {
                return (point, null);
            }

            // For nearly global views the two margins can overlap. Draw the nearest copy once.
            var delta = point.X - (viewport.EnvelopeMinX!.Value + viewport.EnvelopeMaxX!.Value) / 2;
            if (Math.Abs(delta) > 180)
            {
                point = new NpgsqlPoint(point.X - Math.CopySign(360, delta), point.Y);
            }

            return (point, addPoint);
        }
    }

    private RasterPointWindow? ResolveRasterPointWindow(FeatureQuery query, RasterPointMargin margin)
    {
        if (query.SpatialFilter is not { } viewport ||
            !CanStreamRasterPoints(query) || !CanReadNativeRasterPoints(query) ||
            margin.Width < 0 || margin.Height < 0 || (margin.Width == 0 && margin.Height == 0) ||
            !double.IsFinite(margin.Width) || !double.IsFinite(margin.Height))
        {
            return null;
        }

        var west = viewport.EnvelopeMinX!.Value - margin.Width;
        var east = viewport.EnvelopeMaxX!.Value + margin.Width;
        var fullWidth = east - west >= 360;
        var limit = (query.OutputSrid ?? _advertisedSrid) == 3857 ? SpatialConstants.WebMercatorMaxLatitude : 90;
        var search = viewport with
        {
            EnvelopeMinX = fullWidth ? -180 : Math.Max(-180, west),
            EnvelopeMinY = Math.Max(-limit, viewport.EnvelopeMinY!.Value - margin.Height),
            EnvelopeMaxX = fullWidth ? 180 : Math.Min(180, east),
            EnvelopeMaxY = Math.Min(limit, viewport.EnvelopeMaxY!.Value + margin.Height)
        };

        // Only include a disjoint strip. A world-spanning window must not repeat its points.
        return new RasterPointWindow(viewport, search, margin.AddPoint)
        {
            AcrossDateline = fullWidth ? null :
                west < -180 ? (west + 360, 180) :
                east > 180 ? (-180, east - 360) : null
        };
    }

    private (string Candidate, string Point, string Mixed) BindRasterWindow(
        SqlBuilder sql, string column, SpatialFilter filter, RasterPointWindow? window)
    {
        var bounds = BindEnvelope(window?.Search ?? filter, sql);
        var envelope = bounds.MakeEnvelope(_storageSrid);
        var candidate = $"{column} && {envelope}";
        var longitude = $"(__honua_wgs84_point)[0] BETWEEN {bounds.Min.X} AND {bounds.Max.X}";
        if (window?.AcrossDateline is { } strip)
        {
            var other = new PointEnvelopeSql(
                (sql.AddParameter(strip.West), bounds.Min.Y), (sql.AddParameter(strip.East), bounds.Max.Y));
            // Keep both GiST predicates under the same row policy and recheck both at full precision.
            candidate = $"({candidate} OR {column} && {other.MakeEnvelope(_storageSrid)})";
            longitude = $"({longitude} OR (__honua_wgs84_point)[0] BETWEEN {other.Min.X} AND {other.Max.X})";
        }

        // A different CRS in either added strip must never reach ST_Intersects.
        var exactEnvelope = window is null ? envelope : BindEnvelope(filter, sql).MakeEnvelope(_storageSrid);
        var mixed = $"ST_Intersects({column}, {exactEnvelope})";
        if (window is not null)
        {
            mixed = $"CASE WHEN {column} && {exactEnvelope} THEN {mixed} ELSE FALSE END";
        }

        var point = $"{longitude} AND (__honua_wgs84_point)[1] BETWEEN {bounds.Min.Y} AND {bounds.Max.Y}";
        return (candidate, point, mixed);
    }
}
