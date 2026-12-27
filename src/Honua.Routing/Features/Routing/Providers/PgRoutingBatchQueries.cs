// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

internal sealed partial class PgRoutingProvider
{
    private enum SourceInclusion
    {
        Excluded,
        Included,
    }

    private enum EdgeOrientation
    {
        Forward,
        Reversed,
    }

    private readonly record struct RoutingSqlSpec(string EdgesSql, string? RestrictionsSql);

    private readonly record struct OneToManyCostQuery(
        RoutingSqlSpec Sql,
        long SourceVertex,
        long[] DestinationVertices);

    private readonly record struct OneToManyPaths(
        NetworkDataset Dataset,
        RoutingSqlSpec Sql,
        long SourceVertex)
    {
        public required long[] Targets { get; init; }
    }

    private readonly record struct ClosestFacilityLegTarget(
        NetworkDataset Dataset,
        RoutingSqlSpec Sql,
        int OutSrid);

    private readonly record struct ClosestFacilityTargets(
        long IncidentVertex,
        IReadOnlyList<(RoutePoint Point, long? VertexId)> FacilityVertices,
        IReadOnlyList<(int FacilityId, double Cost)> Ranked);

    private readonly record struct ClosestFacilityBatchRequest(
        ClosestFacilityLegTarget Target,
        ClosestFacilityTargets Targets,
        EdgeOrientation Orientation);

    private readonly record struct BatchMergeSpec(
        string EdgeTable,
        int OutSrid,
        EdgeOrientation Orientation);

    private readonly record struct BatchMergeQuery(
        BatchMergeSpec Spec,
        IReadOnlyDictionary<long, List<RouteStep>> StepsByTarget);

    private readonly record struct SeparatedTargets(long[] Targets, SourceInclusion Source);

    private readonly record struct SingleFacilityPathQuery(ClosestFacilityBatchRequest Request, long TargetVertex);

    private readonly record struct BatchLegRow(long EndVid, RouteStep? Step, double? Cost);

    private readonly record struct FlattenedBatchSteps(long[] PathIds, long[] EdgeIds, long[] Nodes);

    private static SeparatedTargets SeparateSourceTarget(long sourceVertex, long[] destinationVertices)
    {
        var targets = new List<long>(destinationVertices.Length);
        var source = SourceInclusion.Excluded;
        foreach (var destination in destinationVertices)
        {
            if (destination == sourceVertex)
            {
                source = SourceInclusion.Included;
                continue;
            }

            targets.Add(destination);
        }

        return new SeparatedTargets(targets.ToArray(), source);
    }

    private static Dictionary<string, object?> BuildOneToManyParameters(OneToManyCostQuery query, long[] targets)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["edges_sql"] = query.Sql.EdgesSql,
            ["source"] = query.SourceVertex,
            ["targets"] = targets,
        };
        if (query.Sql.RestrictionsSql is not null)
        {
            parameters["restrictions_sql"] = query.Sql.RestrictionsSql;
        }

        return parameters;
    }

    private static async Task<IReadOnlyDictionary<long, double>> OneToManyCostAsync(
        IDatabaseSession session,
        OneToManyCostQuery query,
        CancellationToken cancellationToken)
    {
        var separated = SeparateSourceTarget(query.SourceVertex, query.DestinationVertices);
        var costs = new Dictionary<long, double>();
        if (separated.Targets.Length > 0)
        {
            var sql = PgRoutingTurnRestrictions.BuildOneToManyCostSql(query.Sql.RestrictionsSql);
            var parameters = BuildOneToManyParameters(query, separated.Targets);
            await foreach (var row in session.QueryAsync(
                               sql,
                               static row => (
                                   EndVid: row.GetFieldValue<long>(0),
                                   Cost: row.IsNull(1) ? double.NaN : row.GetFieldValue<double>(1)),
                               parameters,
                               cancellationToken).ConfigureAwait(false))
            {
                if (double.IsFinite(row.Cost) && row.Cost >= 0)
                {
                    costs[row.EndVid] = row.Cost;
                }
            }
        }

        if (separated.Source == SourceInclusion.Included)
        {
            costs.TryAdd(query.SourceVertex, 0);
        }

        return costs;
    }

    // Computes aggregate cost and geodesic path length in a single routing pass so
    // OD matrix solves avoid running Dijkstra twice per origin; a destination at
    // the source vertex has cost 0 and length 0.
    private static async Task<IReadOnlyDictionary<long, (double Cost, double LengthMeters)>> OneToManyCostAndLengthAsync(
        IDatabaseSession session,
        OneToManyPaths paths,
        CancellationToken cancellationToken)
    {
        var separated = SeparateSourceTarget(paths.SourceVertex, paths.Targets);
        var results = new Dictionary<long, (double Cost, double LengthMeters)>();
        if (separated.Targets.Length > 0)
        {
            var sql = PgRoutingTurnRestrictions.BuildOneToManyCostAndLengthSql(
                paths.Dataset.EdgeTable,
                paths.Sql.RestrictionsSql);
            var parameters = BuildOneToManyParameters(
                new OneToManyCostQuery(paths.Sql, paths.SourceVertex, paths.Targets),
                separated.Targets);
            await foreach (var row in session.QueryAsync(
                               sql,
                               static row => (
                                   EndVid: row.GetFieldValue<long>(0),
                                   Cost: row.IsNull(1) ? (double?)null : row.GetFieldValue<double>(1),
                                   Length: row.IsNull(2) ? 0.0 : row.GetFieldValue<double>(2)),
                               parameters,
                               cancellationToken).ConfigureAwait(false))
            {
                if (row.Cost is { } cost && double.IsFinite(cost) && cost >= 0)
                {
                    var length = double.IsFinite(row.Length) && row.Length >= 0 ? row.Length : 0.0;
                    results[row.EndVid] = (cost, length);
                }
            }
        }

        if (separated.Source == SourceInclusion.Included)
        {
            results.TryAdd(paths.SourceVertex, (0, 0));
        }

        return results;
    }

    private static async Task<IReadOnlyDictionary<long, (string GeometryGeoJson, double LengthMeters)>>
        MaterializeClosestFacilityPathsAsync(
            IDatabaseSession session,
            ClosestFacilityBatchRequest request,
            CancellationToken cancellationToken)
    {
        var distinctTargets = request.Targets.Ranked
            .Select(item => request.Targets.FacilityVertices[item.FacilityId].VertexId!.Value)
            .Where(vertex => vertex != request.Targets.IncidentVertex)
            .Distinct()
            .ToArray();
        if (distinctTargets.Length == 0)
        {
            return new Dictionary<long, (string GeometryGeoJson, double LengthMeters)>();
        }

        if (distinctTargets.Length == 1)
        {
            return await MaterializeSingleFacilityPathAsync(session, new SingleFacilityPathQuery(request, distinctTargets[0]), cancellationToken)
                .ConfigureAwait(false);
        }

        var query = new OneToManyCostQuery(request.Target.Sql, request.Targets.IncidentVertex, distinctTargets);
        var stepsByTarget = await SolveBatchLegsAsync(session, query, cancellationToken).ConfigureAwait(false);
        var mergeSpec = new BatchMergeSpec(request.Target.Dataset.EdgeTable, request.Target.OutSrid, request.Orientation);
        return await BatchMergeEdgeGeometryAsync(
                session,
                new BatchMergeQuery(mergeSpec, stepsByTarget),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyDictionary<long, (string GeometryGeoJson, double LengthMeters)>>
        MaterializeSingleFacilityPathAsync(
            IDatabaseSession session,
            SingleFacilityPathQuery query,
            CancellationToken cancellationToken)
    {
        var request = query.Request;
        var targetVertex = query.TargetVertex;
        var results = new Dictionary<long, (string GeometryGeoJson, double LengthMeters)>();
        var leg = await SolveDijkstraLegAsync(
                session,
                new RouteLegQuery
                {
                    EdgesSql = request.Target.Sql.EdgesSql,
                    RestrictionsSql = request.Target.Sql.RestrictionsSql,
                    SourceVertex = request.Targets.IncidentVertex,
                    TargetVertex = targetVertex,
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (leg is { } legValue && legValue.Steps.Count > 0)
        {
            var reverseLine = request.Orientation == EdgeOrientation.Reversed;
            results[targetVertex] = await MergeEdgeGeometryAsync(
                    session, request.Target.Dataset, legValue.Steps, request.Target.OutSrid, reverseLine, cancellationToken)
                .ConfigureAwait(false);
        }

        return results;
    }

    private static async Task<Dictionary<long, List<RouteStep>>> SolveBatchLegsAsync(
        IDatabaseSession session,
        OneToManyCostQuery query,
        CancellationToken cancellationToken)
    {
        var sql = PgRoutingTurnRestrictions.BuildBatchLegsSql(query.Sql.RestrictionsSql);
        var parameters = BuildOneToManyParameters(query, query.DestinationVertices);
        var stepsByTarget = new Dictionary<long, List<RouteStep>>();
        var invalidTargets = new HashSet<long>();

        await foreach (var row in session.QueryAsync(
                           sql,
                           static row => new BatchLegRow(
                               row.GetFieldValue<long>(0),
                               row.IsNull(1) || row.IsNull(2) ? null : new RouteStep(row.GetFieldValue<long>(1), row.GetFieldValue<long>(2)),
                               row.IsNull(3) ? null : row.GetFieldValue<double>(3)),
                           parameters,
                           cancellationToken).ConfigureAwait(false))
        {
            AccumulateBatchLegRow(row, stepsByTarget, invalidTargets);
        }

        return stepsByTarget;
    }

    private static void AccumulateBatchLegRow(
        BatchLegRow row,
        Dictionary<long, List<RouteStep>> stepsByTarget,
        HashSet<long> invalidTargets)
    {
        if (invalidTargets.Contains(row.EndVid))
        {
            return;
        }

        if (row.Cost is { } rowCost && !double.IsFinite(rowCost))
        {
            invalidTargets.Add(row.EndVid);
            stepsByTarget.Remove(row.EndVid);
            return;
        }

        if (row.Step is { } step)
        {
            if (!stepsByTarget.TryGetValue(row.EndVid, out var steps))
            {
                steps = [];
                stepsByTarget[row.EndVid] = steps;
            }

            steps.Add(step);
        }
    }

    private static FlattenedBatchSteps FlattenBatchSteps(IReadOnlyDictionary<long, List<RouteStep>> stepsByTarget)
    {
        var totalSteps = stepsByTarget.Values.Sum(steps => steps.Count);
        var pathIds = new long[totalSteps];
        var edgeIds = new long[totalSteps];
        var nodes = new long[totalSteps];
        var offset = 0;
        foreach (var (pathId, steps) in stepsByTarget)
        {
            foreach (var step in steps)
            {
                pathIds[offset] = pathId;
                edgeIds[offset] = step.Edge;
                nodes[offset] = step.Node;
                offset++;
            }
        }

        return new FlattenedBatchSteps(pathIds, edgeIds, nodes);
    }

    private static async Task<IReadOnlyDictionary<long, (string GeometryGeoJson, double LengthMeters)>>
        BatchMergeEdgeGeometryAsync(
            IDatabaseSession session,
            BatchMergeQuery query,
            CancellationToken cancellationToken)
    {
        var results = new Dictionary<long, (string GeometryGeoJson, double LengthMeters)>();
        var flattened = FlattenBatchSteps(query.StepsByTarget);
        if (flattened.PathIds.Length == 0)
        {
            return results;
        }

        var mergedLine = query.Spec.Orientation == EdgeOrientation.Reversed
            ? "ST_Reverse(ST_MakeLine(the_geom ORDER BY ord, part_ord))"
            : "ST_MakeLine(the_geom ORDER BY ord, part_ord)";
        var sql = BuildBatchMergeEdgeGeometrySql(query.Spec.EdgeTable, mergedLine);
        await foreach (var row in session.QueryAsync(
                           sql,
                           static row => (
                               PathId: row.GetFieldValue<long>(0),
                               GeometryGeoJson: row.IsNull(1) ? string.Empty : row.GetFieldValue<string>(1),
                               LengthMeters: row.IsNull(2) ? 0.0 : row.GetFieldValue<double>(2)),
                           new Dictionary<string, object?>
                           {
                               ["path_ids"] = flattened.PathIds,
                               ["edge_ids"] = flattened.EdgeIds,
                               ["nodes"] = flattened.Nodes,
                               ["out_srid"] = query.Spec.OutSrid,
                           },
                           cancellationToken).ConfigureAwait(false))
        {
            results[row.PathId] = (row.GeometryGeoJson, row.LengthMeters);
        }

        return results;
    }

    private static string BuildBatchMergeEdgeGeometrySql(string edgeTable, string mergedLineExpression)
        => $"""
            WITH steps AS (
                SELECT p.path_id, e.gid, n.node, e.ord
                FROM unnest(@path_ids) WITH ORDINALITY AS p(path_id, ord)
                JOIN unnest(@edge_ids) WITH ORDINALITY AS e(gid, ord) USING (ord)
                JOIN unnest(@nodes)    WITH ORDINALITY AS n(node, ord) USING (ord)
            ),
            oriented AS (
                SELECT s.path_id, s.ord, w.the_geom AS raw_geom, (w.source <> s.node) AS is_reversed
                FROM steps s JOIN {edgeTable} w ON w.gid = s.gid
            ),
            parts AS (
                SELECT o.path_id, o.ord,
                    CASE WHEN o.is_reversed THEN -COALESCE(d.path[1], 1) ELSE COALESCE(d.path[1], 1) END AS part_ord,
                    CASE WHEN o.is_reversed THEN ST_Reverse(d.geom) ELSE d.geom END AS the_geom
                FROM oriented o
                CROSS JOIN LATERAL ST_Dump(ST_LineMerge(o.raw_geom)) AS d
                WHERE GeometryType(d.geom) = 'LINESTRING'
            ),
            lengths AS (
                SELECT path_id, COALESCE(SUM(ST_Length(raw_geom::geography)), 0) AS length_m
                FROM oriented GROUP BY path_id
            )
            SELECT p.path_id,
                ST_AsGeoJSON(ST_Transform({mergedLineExpression}, @out_srid)) AS geojson,
                COALESCE(l.length_m, 0) AS length_m
            FROM parts p
            LEFT JOIN lengths l ON l.path_id = p.path_id
            GROUP BY p.path_id, l.length_m;
            """;
}
