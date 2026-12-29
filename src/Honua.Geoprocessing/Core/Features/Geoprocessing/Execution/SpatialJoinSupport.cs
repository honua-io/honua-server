// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.SpatialAnalytics.Domain;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Distance;
using NtsEnvelope = NetTopologySuite.Geometries.Envelope;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal static class SpatialJoinSupport
{
    internal const string JoinCountAttribute = "JOIN_COUNT";

    internal const long DefaultMaxCarriedMatchValues = 20_000_000L;

    private const double MinimumLongitudeGroundScale = 1e-6;

    // WGS 84 bounds rounded down: a degree of latitude is shortest at the equator (110 574 m) and a
    // degree of longitude spans at least 111 319 m times the cosine of its latitude.
    private const double MinimumMetersPerDegreeOfLatitude = 110_570;
    private const double EquatorialMetersPerDegreeOfLongitude = 111_319;

    internal static STRtree<IFeature> BuildIndex(
        IReadOnlyList<IFeature> joinFeatures,
        CancellationToken cancellationToken)
    {
        var index = new STRtree<IFeature>();
        foreach (var feature in joinFeatures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var geometry = feature.Geometry;
            if (geometry is not null && !geometry.IsEmpty)
            {
                index.Insert(geometry.EnvelopeInternal, feature);
            }
        }

        index.Build();
        return index;
    }

    internal static Feature Join(
        IFeature target,
        STRtree<IFeature> index,
        SpatialJoinPredicate predicate,
        double distance,
        IReadOnlyList<string> carryFields,
        IReadOnlyList<StatisticsSupport.StatSpec> stats,
        MatchBudget? budget = null,
        int? srid = null,
        CancellationToken cancellationToken = default)
    {
        var attributes = OverlayExecutorSupport.CopyAttributes(target);
        var uniqueCarryFields = carryFields
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var carried = new Dictionary<string, List<object?>>(StringComparer.Ordinal);
        foreach (var field in uniqueCarryFields)
        {
            carried[field] = [];
        }

        var accumulators = new Dictionary<string, StatisticsSupport.FieldAccumulator>(StringComparer.Ordinal);
        foreach (var spec in stats.Where(spec => spec.Kind != StatisticsSupport.StatKind.Count && !accumulators.ContainsKey(spec.Field)))
        {
            accumulators[spec.Field] = new StatisticsSupport.FieldAccumulator();
        }

        long matchCount = 0;
        var geometry = target.Geometry;
        var effectiveSrid = srid ?? (geometry?.SRID > 0 ? geometry.SRID : 0);
        var isGeographic = effectiveSrid > 0 && GeodesicGeometryOperations.IsGeographicSrid(effectiveSrid);
        if (geometry is not null && !geometry.IsEmpty)
        {
            var queryEnvelope = QueryEnvelope(geometry, predicate, distance, isGeographic);
            var candidates = isGeographic ? QueryWrapped(index, queryEnvelope) : index.Query(queryEnvelope);
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget?.ChargeCandidate();

                if (!Matches(candidate.Geometry, geometry, predicate, distance, isGeographic))
                {
                    continue;
                }

                matchCount++;

                // Carried values are what actually grow without bound: two highly
                // overlapping layers buffer targets x matches x fields values before the
                // artifact-size check ever runs. Charge each one against the shared
                // budget so the job fails fast instead of exhausting the worker.
                budget?.Charge(uniqueCarryFields.Count);

                foreach (var field in uniqueCarryFields)
                {
                    carried[field].Add(ReadValue(candidate, field));
                }

                StatisticsSupport.Accumulate(candidate, stats, accumulators);
            }
        }

        // Carried attributes FIRST, computed fields after. A dataset whose attributes include
        // JOIN_COUNT (or a caller naming it in outputFields) otherwise overwrote the computed
        // count with the carried array, so the result silently violated the contract every
        // consumer reads. The computed field is the one this process
        // promises, so it wins the collision.
        foreach (var field in uniqueCarryFields)
        {
            OverlayExecutorSupport.Upsert(attributes, field, carried[field].ToArray());
        }

        OverlayExecutorSupport.Upsert(attributes, JoinCountAttribute, matchCount);

        foreach (var spec in stats)
        {
            object? value = spec.Kind == StatisticsSupport.StatKind.Count
                ? matchCount
                : accumulators.TryGetValue(spec.Field, out var accumulator)
                    ? accumulator.Resolve(spec.Kind)
                    : null;
            OverlayExecutorSupport.Upsert(attributes, spec.OutputName, value);
        }

        return new Feature(target.Geometry, attributes);
    }

    internal sealed class FeatureDistance : IItemDistance<NtsEnvelope, IFeature>
    {
        internal static readonly FeatureDistance Instance = new();

        public double Distance(IBoundable<NtsEnvelope, IFeature> item1, IBoundable<NtsEnvelope, IFeature> item2)
        {
            var first = item1.Item?.Geometry;
            var second = item2.Item?.Geometry;
            if (first is null || first.IsEmpty || second is null || second.IsEmpty)
            {
                return double.PositiveInfinity;
            }

            return first.Distance(second);
        }
    }

    // Candidate evaluations and carried values have separate ceilings because rejected pairs burn CPU without growing the carried-value count.
    internal sealed class MatchBudget
    {
        internal const long DefaultCandidateEvaluations = 50_000_000L;

        private readonly long _limit;
        private readonly long _candidateLimit;
        private long _used;
        private long _candidatesEvaluated;

        // The candidate ceiling does not derive from the carried-value ceiling, so lowering one does not crush a join that was not pathological.
        internal MatchBudget(long limit, long? candidateLimit = null)
        {
            _limit = limit;
            _candidateLimit = candidateLimit ?? DefaultCandidateEvaluations;
        }

        internal void ChargeCandidate()
        {
            _candidatesEvaluated++;
            if (_candidatesEvaluated > _candidateLimit)
            {
                throw new TransformInputException(
                    $"the join exceeded the cumulative candidate budget of {_candidateLimit} "
                    + "spatial comparisons; the inputs' envelopes overlap too broadly for this "
                    + "method. Narrow the selection (where/bbox) or use a more selective spatial "
                    + "method.");
            }
        }

        internal void Charge(int count)
        {
            if (count <= 0)
            {
                return;
            }

            _used += count;
            if (_used > _limit)
            {
                throw new TransformInputException(
                    $"the join exceeded the cumulative match budget of {_limit} carried values; "
                    + "narrow the selection (where/bbox), carry fewer 'outputFields', or use a less "
                    + "permissive spatial method.");
            }
        }
    }

    internal static object? ReadValue(IFeature feature, string field)
        => feature.Attributes is not null && feature.Attributes.Exists(field)
            ? feature.Attributes.GetOptionalValue(field)
            : null;

    private static NtsEnvelope QueryEnvelope(
        NtsGeometry targetGeometry,
        SpatialJoinPredicate predicate,
        double distance,
        bool isGeographic)
    {
        var envelope = targetGeometry.EnvelopeInternal.Copy();
        if (predicate == SpatialJoinPredicate.DWithin)
        {
            if (isGeographic)
            {
                // Convert meter distance to conservative latitude/longitude degree margins.
                var latDeg = distance / 110_574.0;
                var maxAbsLat = Math.Min(89.9, Math.Max(Math.Abs(envelope.MinY), Math.Abs(envelope.MaxY)) + latDeg);
                var lonDeg = maxAbsLat >= 89.5
                    ? 180.0
                    : distance / (111_320.0 * Math.Cos(maxAbsLat * Math.PI / 180.0));
                envelope.ExpandBy(lonDeg, latDeg);
            }
            else
            {
                envelope.ExpandBy(distance);
            }
        }

        return envelope;
    }

    private static bool Matches(
        NtsGeometry? joinGeometry,
        NtsGeometry targetGeometry,
        SpatialJoinPredicate predicate,
        double distance,
        bool isGeographic)
    {
        if (joinGeometry is null || joinGeometry.IsEmpty)
        {
            return false;
        }

        return predicate switch
        {
            SpatialJoinPredicate.JoinContainsTarget => joinGeometry.Contains(targetGeometry),
            SpatialJoinPredicate.TargetContainsJoin => targetGeometry.Contains(joinGeometry),
            SpatialJoinPredicate.DWithin when isGeographic => IsWithinGeodesicMeters(joinGeometry, targetGeometry, distance),
            SpatialJoinPredicate.DWithin => joinGeometry.IsWithinDistance(targetGeometry, distance),
            _ => joinGeometry.Intersects(targetGeometry),
        };
    }

    private static bool IsWithinGeodesicMeters(NtsGeometry first, NtsGeometry second, double distanceMeters)
        => GeodesicDistanceMeters(first, second) <= distanceMeters;

    // Ellipsoidal distance between the closest points of two WGS 84 geometries; 0 when they touch.
    internal static double GeodesicDistanceMeters(NtsGeometry first, NtsGeometry second)
    {
        if (first.Intersects(second))
        {
            return 0;
        }

        // A degree of longitude shrinks with latitude, so the nearest pair is chosen with longitude
        // scaled to ground length; picking it in raw degrees can measure a farther member instead.
        var shiftX = AntimeridianShiftDegrees(first, second);
        var alignedSecond = shiftX == 0.0
            ? second
            : AffineTransformation.TranslationInstance(shiftX, 0.0).Transform(second);
        var longitudeScale = LongitudeGroundScale(first, alignedSecond);
        var toGround = AffineTransformation.ScaleInstance(longitudeScale, 1);
        var nearest = DistanceOp.NearestPoints(toGround.Transform(first), toGround.Transform(alignedSecond));
        if (nearest is null || nearest.Length < 2)
        {
            return double.PositiveInfinity;
        }

        var meters = GeodesicGeometryOperations.ComputeEllipsoidalDistanceMeters(
            nearest[0].Y, nearest[0].X / longitudeScale,
            nearest[1].Y, nearest[1].X / longitudeScale - shiftX);
        return double.IsFinite(meters) ? meters : double.PositiveInfinity;
    }

    internal readonly record struct NearestGroundSearchOptions(
        double MaxDistanceMeters = 0d,
        MatchBudget? Budget = null,
        CancellationToken CancellationToken = default);

    // The index ranks in degrees, which do not order ground distance, so the planar nearest only
    // bounds the search: its ellipsoidal distance, turned into degrees with the shortest degree of
    // latitude and the shortest degree of longitude in the band, encloses every closer feature.
    internal static IFeature? NearestOnGround(STRtree<IFeature> index, NtsGeometry geometry, double maxDistanceMeters = 0d)
        => NearestOnGround(index, geometry, new NearestGroundSearchOptions(maxDistanceMeters));

    internal static IFeature? NearestOnGround(STRtree<IFeature> index, NtsGeometry geometry, NearestGroundSearchOptions options)
    {
        var planar = index.NearestNeighbour(geometry.EnvelopeInternal, new Feature(geometry, null), FeatureDistance.Instance);
        if (planar?.Geometry is not { IsEmpty: false } planarGeometry)
        {
            return null;
        }

        var reachMeters = GeodesicDistanceMeters(geometry, planarGeometry);
        if (!double.IsFinite(reachMeters))
        {
            return planar;
        }

        if (options.MaxDistanceMeters > 0d)
        {
            reachMeters = Math.Min(reachMeters, options.MaxDistanceMeters);
        }

        var search = ExpandGroundEnvelope(geometry.EnvelopeInternal, reachMeters);
        return FindNearestInEnvelope(QueryWrapped(index, search), geometry, options);
    }

    private static IFeature? FindNearestInEnvelope(
        IEnumerable<IFeature> candidates,
        NtsGeometry geometry,
        NearestGroundSearchOptions options)
    {
        var budget = options.Budget ?? new MatchBudget(DefaultMaxCarriedMatchValues);
        IFeature? best = null;
        var bestDistance = double.PositiveInfinity;
        foreach (var candidate in candidates)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            budget.ChargeCandidate();
            if (candidate.Geometry is not { IsEmpty: false } candidateGeometry)
            {
                continue;
            }

            var distance = GeodesicDistanceMeters(geometry, candidateGeometry);
            if (!double.IsFinite(distance) || distance >= bestDistance)
            {
                continue;
            }

            bestDistance = distance;
            best = candidate;
        }

        return best;
    }

    private static NtsEnvelope ExpandGroundEnvelope(NtsEnvelope source, double reachMeters)
    {
        var search = source.Copy();
        var latitudeReach = reachMeters / MinimumMetersPerDegreeOfLatitude;
        var polewardLatitude = Math.Min(Math.Max(Math.Abs(search.MinY - latitudeReach), Math.Abs(search.MaxY + latitudeReach)), 90.0);
        var longitudeScale = Math.Max(Math.Cos(polewardLatitude * Math.PI / 180.0), MinimumLongitudeGroundScale);
        search.ExpandBy(reachMeters / (EquatorialMetersPerDegreeOfLongitude * longitudeScale), latitudeReach);
        return search;
    }

    private static IEnumerable<IFeature> QueryWrapped(STRtree<IFeature> index, NtsEnvelope envelope)
    {
        if (envelope.Width >= 360.0)
        {
            return index.Query(new NtsEnvelope(-1e9, 1e9, envelope.MinY, envelope.MaxY));
        }

        var seen = new HashSet<IFeature>(ReferenceEqualityComparer.Instance);
        // Query the unclipped envelope first so indexed features stored beyond -180..180 are matched directly.
        CollectRange(index, envelope, seen);
        if (envelope.MaxX > 0.0)
        {
            CollectRange(index, new NtsEnvelope(envelope.MinX - 360.0, envelope.MaxX - 360.0, envelope.MinY, envelope.MaxY), seen);
        }

        if (envelope.MinX < 0.0)
        {
            CollectRange(index, new NtsEnvelope(envelope.MinX + 360.0, envelope.MaxX + 360.0, envelope.MinY, envelope.MaxY), seen);
        }

        return seen;
    }

    private static void CollectRange(STRtree<IFeature> index, NtsEnvelope range, HashSet<IFeature> seen)
    {
        if (range.MinX <= range.MaxX)
        {
            foreach (var feature in index.Query(range))
            {
                seen.Add(feature);
            }
        }
    }

    private static double AntimeridianShiftDegrees(NtsGeometry first, NtsGeometry second)
    {
        var delta = second.EnvelopeInternal.Centre.X - first.EnvelopeInternal.Centre.X;
        return delta > 180.0 ? -360.0 : delta < -180.0 ? 360.0 : 0.0;
    }

    private static double LongitudeGroundScale(NtsGeometry first, NtsGeometry second)
    {
        var extent = first.EnvelopeInternal.Copy();
        extent.ExpandToInclude(second.EnvelopeInternal);
        return Math.Max(Math.Cos(extent.Centre.Y * Math.PI / 180.0), MinimumLongitudeGroundScale);
    }
}
