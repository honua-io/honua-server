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

    internal sealed record NearSearchRequest
    {
        public required FeatureCollection NearLayer { get; init; }

        public required StepInputReader Inputs { get; init; }

        public CrsMeasurementFrame? MeasurementFrame { get; init; }
    }

    // On a geographic CRS the nearest neighbour is chosen by ellipsoidal distance and reported in metres;
    // a degree of longitude shrinks with latitude, so planar degrees rank neighbours wrongly.
    public sealed class NearSearch
    {
        private readonly FeatureCollection _nearLayer;
        private readonly long[] _nearIds;
        private readonly NearGroundIndex? _ground;

        private NearSearch(FeatureCollection nearLayer, NearSearchConfig config, NearGroundIndex? ground)
        {
            _nearLayer = nearLayer;
            _nearIds = config.NearIds;
            SearchRadius = config.SearchRadius;
            _ground = ground;
        }

        public double SearchRadius { get; }

        public bool IsOnGround => _ground is not null;

        public static async ValueTask<NearSearch> CreateAsync(
            NearSearchRequest request,
            CancellationToken cancellationToken)
        {
            var idField = request.Inputs.GetOrDefault("nearIdField", string.Empty);
            var nearIds = ResolveIds(request.NearLayer, string.IsNullOrWhiteSpace(idField) ? null : idField);
            var config = new NearSearchConfig(nearIds, ReadSearchRadius(request.Inputs));
            var isGeographic = await IsGeographicAsync(request.NearLayer, request.MeasurementFrame, cancellationToken)
                .ConfigureAwait(false);
            var ground = isGeographic ? BuildGroundIndex(request.NearLayer, nearIds, cancellationToken) : null;
            return new NearSearch(request.NearLayer, config, ground);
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
            var nearest = SpatialJoinSupport.NearestOnGround(_ground!.Index, inputGeometry, SearchRadius);
            return nearest is null
                ? (NoNeighbourFid, double.PositiveInfinity)
                : (_ground.Ids[nearest], SpatialJoinSupport.GeodesicDistanceMeters(inputGeometry, nearest.Geometry));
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

        private static NearGroundIndex BuildGroundIndex(
            FeatureCollection nearLayer,
            long[] nearIds,
            CancellationToken cancellationToken)
        {
            var index = SpatialJoinSupport.BuildIndex(nearLayer, cancellationToken);
            var ids = new Dictionary<IFeature, long>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < nearLayer.Count; i++)
            {
                ids[nearLayer[i]] = nearIds[i];
            }

            return new NearGroundIndex(index, ids);
        }

        private static async ValueTask<bool> IsGeographicAsync(
            FeatureCollection nearLayer,
            CrsMeasurementFrame? measurementFrame,
            CancellationToken cancellationToken)
        {
            var srid = nearLayer.Select(feature => feature.Geometry?.SRID ?? 0).FirstOrDefault(code => code > 0);
            if (srid <= 0)
            {
                return false;
            }

            var units = await (measurementFrame ?? new CrsMeasurementFrame())
                .ResolveUnitsAsync(srid, cancellationToken)
                .ConfigureAwait(false);
            return units.IsGeographic;
        }

        private readonly record struct NearSearchConfig(long[] NearIds, double SearchRadius);

        private sealed record NearGroundIndex(STRtree<IFeature> Index, Dictionary<IFeature, long> Ids);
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
