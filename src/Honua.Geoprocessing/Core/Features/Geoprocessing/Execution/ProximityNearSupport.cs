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
        if (string.IsNullOrWhiteSpace(idField))
        {
            return ordinal;
        }

        if (feature.Attributes is null || !feature.Attributes.Exists(idField))
        {
            throw new TransformInputException(
                $"ID field '{idField}' was not found on feature at row {ordinal}.");
        }

        var raw = feature.Attributes.GetOptionalValue(idField);
        return ParseWholeNumberId(raw, idField, ordinal);
    }

    private static long ParseWholeNumberId(object? raw, string idField, int ordinal)
        => raw switch
        {
            null => throw new TransformInputException(
                $"ID field '{idField}' is null on feature at row {ordinal}."),
            long l => l,
            int i => i,
            short s => s,
            sbyte sb => sb,
            byte b => b,
            ushort us => us,
            uint ui => ui,
            string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => throw new TransformInputException(
                $"ID field '{idField}' must hold whole numbers; got '{raw}' on feature at row {ordinal}."),
        };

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
        private readonly DistanceMetric _metric;
        private readonly NearGroundIndex? _index;

        private NearSearch(DistanceMetric metric, NearSearchConfig config, NearGroundIndex? index)
        {
            _metric = metric;
            SearchRadius = config.SearchRadius;
            _index = index;
        }

        public double SearchRadius { get; }

        public bool IsOnGround => _metric == DistanceMetric.Geographic;

        public static async ValueTask<NearSearch> CreateAsync(
            NearSearchRequest request,
            CancellationToken cancellationToken)
        {
            var idField = request.Inputs.GetOrDefault("nearIdField", string.Empty);
            var nearIds = ResolveIds(request.NearLayer, string.IsNullOrWhiteSpace(idField) ? null : idField);
            var config = new NearSearchConfig(nearIds, ReadSearchRadius(request.Inputs));
            var metric = await IsGeographicAsync(request.NearLayer, request.MeasurementFrame, cancellationToken)
                .ConfigureAwait(false)
                ? DistanceMetric.Geographic
                : DistanceMetric.Planar;
            var index = BuildIndex(request.NearLayer, nearIds, cancellationToken);
            return new NearSearch(metric, config, index);
        }

        private enum DistanceMetric
        {
            Planar,
            Geographic,
        }

        public NearResult FindNearest(
            NetTopologySuite.Geometries.Geometry? inputGeometry,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (inputGeometry is null || inputGeometry.IsEmpty || _index is null)
            {
                return NotFound;
            }

            var (bestFid, bestDist) = IsOnGround
                ? NearestOnGround(inputGeometry, cancellationToken)
                : NearestPlanar(inputGeometry, cancellationToken);
            if (double.IsInfinity(bestDist) || (SearchRadius > 0d && bestDist > SearchRadius))
            {
                return NotFound;
            }

            return new NearResult(bestFid, bestDist, true);
        }

        private (long Fid, double Distance) NearestOnGround(
            NetTopologySuite.Geometries.Geometry inputGeometry,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nearest = SpatialJoinSupport.NearestOnGround(_index!.Index, inputGeometry, SearchRadius);
            cancellationToken.ThrowIfCancellationRequested();
            return nearest is null
                ? (NoNeighbourFid, double.PositiveInfinity)
                : (_index.Ids[nearest], SpatialJoinSupport.GeodesicDistanceMeters(inputGeometry, nearest.Geometry));
        }

        private (long Fid, double Distance) NearestPlanar(
            NetTopologySuite.Geometries.Geometry inputGeometry,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nearest = _index!.Index.NearestNeighbour(
                inputGeometry.EnvelopeInternal,
                new Feature(inputGeometry, null),
                SpatialJoinSupport.FeatureDistance.Instance);
            cancellationToken.ThrowIfCancellationRequested();
            if (nearest?.Geometry is not { IsEmpty: false } candidateGeometry)
            {
                return (NoNeighbourFid, double.PositiveInfinity);
            }

            return (_index.Ids[nearest], inputGeometry.Distance(candidateGeometry));
        }

        private static NearGroundIndex? BuildIndex(
            FeatureCollection nearLayer,
            long[] nearIds,
            CancellationToken cancellationToken)
        {
            var ids = new Dictionary<IFeature, long>(ReferenceEqualityComparer.Instance);
            var hasIndexedGeometry = false;
            for (var i = 0; i < nearLayer.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var geometry = nearLayer[i].Geometry;
                if (geometry is not null && !geometry.IsEmpty)
                {
                    ids[nearLayer[i]] = nearIds[i];
                    hasIndexedGeometry = true;
                }
            }

            if (!hasIndexedGeometry)
            {
                return null;
            }

            var index = SpatialJoinSupport.BuildIndex(nearLayer, cancellationToken);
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
