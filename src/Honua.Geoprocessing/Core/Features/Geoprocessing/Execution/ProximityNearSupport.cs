// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using NetTopologySuite.Features;
using NetTopologySuite.Index.Strtree;

namespace Honua.Geoprocessing.Execution;

internal static class ProximityNearSupport
{
    public const long NoNeighbourFid = -1;

    public readonly record struct NearResult(long NearFid, double NearDist, bool Found);

    public static long[] ResolveIds(FeatureCollection layer, string? idField)
    {
        var ids = new long[layer.Count];
        for (var i = 0; i < layer.Count; i++)
        {
            ids[i] = ResolveId(layer[i], idField, i);
        }

        return ids;
    }

    public static long ResolveId(IFeature feature, string? idField, int ordinal)
    {
        if (!string.IsNullOrWhiteSpace(idField)
            && feature.Attributes is not null
            && feature.Attributes.Exists(idField))
        {
            var raw = feature.Attributes.GetOptionalValue(idField);
            switch (raw)
            {
                case null:
                    break;
                case long l:
                    return l;
                case int i:
                    return i;
                case short s:
                    return s;
                default:
                    if (long.TryParse(
                        Convert.ToString(raw, CultureInfo.InvariantCulture),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsed))
                    {
                        return parsed;
                    }

                    break;
            }
        }

        return ordinal;
    }

    // On a geographic CRS the nearest neighbour is chosen by ellipsoidal distance and reported in metres;
    // a degree of longitude shrinks with latitude, so planar degrees rank neighbours wrongly.
    public sealed class NearSearch
    {
        private readonly FeatureCollection _nearLayer;
        private readonly long[] _nearIds;
        private readonly STRtree<IFeature>? _groundIndex;
        private readonly Dictionary<IFeature, long>? _groundIds;

        private NearSearch(FeatureCollection nearLayer, long[] nearIds, double searchRadius, CancellationToken cancellationToken)
        {
            _nearLayer = nearLayer;
            _nearIds = nearIds;
            SearchRadius = searchRadius;
            if (!IsGeographic(nearLayer))
            {
                return;
            }

            _groundIndex = SpatialJoinSupport.BuildIndex(nearLayer, cancellationToken);
            _groundIds = new Dictionary<IFeature, long>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < nearLayer.Count; i++)
            {
                _groundIds[nearLayer[i]] = nearIds[i];
            }
        }

        public double SearchRadius { get; }

        public bool IsOnGround => _groundIndex is not null;

        public static NearSearch Create(FeatureCollection nearLayer, StepInputReader inputs, CancellationToken cancellationToken)
        {
            var idField = inputs.GetOrDefault("nearIdField", string.Empty);
            var nearIds = ResolveIds(nearLayer, string.IsNullOrWhiteSpace(idField) ? null : idField);
            return new NearSearch(nearLayer, nearIds, ReadSearchRadius(inputs), cancellationToken);
        }

        public NearResult FindNearest(NetTopologySuite.Geometries.Geometry? inputGeometry)
        {
            if (inputGeometry is null || inputGeometry.IsEmpty)
            {
                return NotFound;
            }

            var (bestFid, bestDist) = IsOnGround ? NearestOnGround(inputGeometry) : NearestPlanar(inputGeometry);
            if (double.IsInfinity(bestDist) || (SearchRadius > 0d && bestDist > SearchRadius))
            {
                return NotFound;
            }

            return new NearResult(bestFid, bestDist, true);
        }

        private (long Fid, double Distance) NearestOnGround(NetTopologySuite.Geometries.Geometry inputGeometry)
        {
            var nearest = SpatialJoinSupport.NearestOnGround(_groundIndex!, inputGeometry);
            return nearest is null
                ? (NoNeighbourFid, double.PositiveInfinity)
                : (_groundIds![nearest], SpatialJoinSupport.GeodesicDistanceMeters(inputGeometry, nearest.Geometry));
        }

        private (long Fid, double Distance) NearestPlanar(NetTopologySuite.Geometries.Geometry inputGeometry)
        {
            var bestDist = double.PositiveInfinity;
            var bestFid = NoNeighbourFid;
            for (var i = 0; i < _nearLayer.Count; i++)
            {
                var candidate = _nearLayer[i].Geometry;
                if (candidate is null || candidate.IsEmpty)
                {
                    continue;
                }

                var distance = inputGeometry.Distance(candidate);
                if (distance < bestDist)
                {
                    bestDist = distance;
                    bestFid = _nearIds[i];
                }
            }

            return (bestFid, bestDist);
        }

        private static bool IsGeographic(FeatureCollection nearLayer)
            => nearLayer.Select(feature => feature.Geometry?.SRID ?? 0).FirstOrDefault(srid => srid > 0) is > 0 and var srid
                && GeodesicGeometryOperations.IsGeographicSrid(srid);
    }

    private static NearResult NotFound => new(NoNeighbourFid, NoNeighbourFid, false);

    public static double ReadSearchRadius(StepInputReader inputs)
    {
        if (!inputs.TryGet("searchRadius", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return 0d;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var radius)
            || double.IsNaN(radius) || double.IsInfinity(radius) || radius < 0d)
        {
            throw new TransformInputException(
                $"'searchRadius' must be a non-negative finite number, got '{raw}'");
        }

        return radius;
    }
}
