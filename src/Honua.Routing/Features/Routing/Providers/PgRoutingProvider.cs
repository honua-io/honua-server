// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Routing.Features.Routing.Providers;

internal sealed partial class PgRoutingProvider : IRoutingProvider
{
    public const string ProviderName = "pgrouting";

    private readonly IDatabaseSessionFactory _sessionFactory;
    private readonly ILogger<PgRoutingProvider> _logger;
    private readonly INetworkDatasetResolver _datasetResolver;
    private readonly string _networkDatasetId;
    private readonly int _maxStops;
    private readonly int _maxFacilities;
    private readonly int _maxBreaks;
    private readonly int _maxBarriers;
    private readonly int _maxIncidents;
    private readonly int _maxSolvePairs;
    private readonly int _maxClosestFacilities;
    private readonly int _maxOrigins;
    private readonly int _maxDestinations;
    private readonly int _maxLocationAllocationFacilities;
    private readonly int _maxDemandPoints;
    private readonly double _maxTravelTimeAreaMinutes;
    private readonly double _maxTravelTimeAreaMeters;
    private readonly int _maxVerticesPerBarrier;
    private readonly int _maxTotalBarrierVertices;
    private readonly int _maxPartsPerBarrier;
    private readonly RoutingSolveCapacityLimiter _capacityLimiter;

    // Declared physical unit of the topology's cost/reverse_cost weights. All
    // time conversions (route time outputs, isochrone @break_cost, and the
    // closest-facility / OD-cost-matrix cutoffs) go through
    // RoutingCostUnitConverter against this unit so the cost-unit contract is
    // applied in exactly one place.
    private readonly RoutingCostUnit _costUnit;

    public PgRoutingProvider(
        IDatabaseSessionFactory sessionFactory,
        ILogger<PgRoutingProvider> logger)
        : this(
            sessionFactory,
            logger,
            new DefaultNetworkDatasetResolver(),
            Options.Create(new RoutingConfiguration()),
            new RoutingSolveCapacityLimiter())
    {
    }

    public PgRoutingProvider(
        IDatabaseSessionFactory sessionFactory,
        ILogger<PgRoutingProvider> logger,
        INetworkDatasetResolver datasetResolver,
        IOptions<RoutingConfiguration> options,
        RoutingSolveCapacityLimiter capacityLimiter)
    {
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _datasetResolver = datasetResolver ?? throw new ArgumentNullException(nameof(datasetResolver));
        var config = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _networkDatasetId = string.IsNullOrWhiteSpace(config.NetworkDatasetId)
            ? NetworkDataset.DefaultId
            : config.NetworkDatasetId;
        _costUnit = config.CostUnit;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MaxSolvePairs);

        _maxStops = config.MaxStops;
        _maxFacilities = config.MaxFacilities;
        _maxBreaks = config.MaxBreaks;
        _maxBarriers = config.MaxBarriers;
        _maxIncidents = config.MaxIncidents;
        _maxSolvePairs = config.MaxSolvePairs;
        _maxClosestFacilities = config.MaxClosestFacilities;
        _maxOrigins = config.MaxOrigins;
        _maxDestinations = config.MaxDestinations;
        _maxLocationAllocationFacilities = config.MaxLocationAllocationFacilities;
        _maxDemandPoints = config.MaxDemandPoints;
        _maxTravelTimeAreaMinutes = config.MaxTravelTimeAreaMinutes;
        _maxTravelTimeAreaMeters = config.MaxTravelTimeAreaMeters;
        _maxVerticesPerBarrier = config.MaxVerticesPerBarrier > 0
            ? config.MaxVerticesPerBarrier
            : RoutingBarrierValidation.DefaultMaxVerticesPerBarrier;
        _maxTotalBarrierVertices = config.MaxTotalBarrierVertices > 0
            ? config.MaxTotalBarrierVertices
            : RoutingBarrierValidation.DefaultMaxTotalBarrierVertices;
        _maxPartsPerBarrier = config.MaxPartsPerBarrier > 0
            ? config.MaxPartsPerBarrier
            : RoutingBarrierValidation.DefaultMaxPartsPerBarrier;
        _capacityLimiter = capacityLimiter ?? throw new ArgumentNullException(nameof(capacityLimiter));
    }

    private void ValidateBarriers(IReadOnlyList<RouteBarrier> barriers)
    {
        if (barriers.Count > _maxBarriers)
        {
            throw new RoutingSolveBudgetExceededException(
                $"Barrier count {barriers.Count} exceeds the maximum of {_maxBarriers}.");
        }

        var error = RoutingBarrierValidation.ValidateComplexity(
            barriers,
            _maxVerticesPerBarrier,
            _maxTotalBarrierVertices,
            _maxPartsPerBarrier);
        if (error is not null)
        {
            throw new RoutingSolveBudgetExceededException(error);
        }
    }

    private async Task<NetworkDataset> ResolveDatasetAsync(CancellationToken cancellationToken)
    {
        var dataset = await _datasetResolver.ResolveAsync(_networkDatasetId, cancellationToken).ConfigureAwait(false);
        return dataset ?? throw new InvalidOperationException(
            $"Network dataset '{_networkDatasetId}' is not registered.");
    }

    // Edges-SQL builders for outbound traversal (cost from source to target) and for
    // the reversed graph (source/target swapped) so service-area "to facility"
    // coverage computes who can reach the facility within the cost cutoff. The edge
    // table name comes from the resolved NetworkDataset; it is a validated
    // schema-qualified identifier (the registry rejects non-conforming names and the
    // built-in default is a trusted constant), so it is safe to embed in the SQL text
    // that pgRouting re-parses (which cannot reference bound parameters). No user
    // value is interpolated.
    private static void ValidateFinitePoints(IReadOnlyList<RoutePoint> points, string label)
    {
        for (var index = 0; index < points.Count; index++)
        {
            var point = points[index];
            if (!double.IsFinite(point.Lon) || !double.IsFinite(point.Lat))
            {
                throw new RoutingSolveBudgetExceededException(
                    $"{label} coordinates must be finite numbers.");
            }
        }
    }

    private static void ValidateDemandPoints(IReadOnlyList<DemandPoint> demandPoints)
    {
        for (var index = 0; index < demandPoints.Count; index++)
        {
            var demandPoint = demandPoints[index];
            if (!double.IsFinite(demandPoint.Location.Lon) || !double.IsFinite(demandPoint.Location.Lat))
            {
                throw new RoutingSolveBudgetExceededException(
                    "Location allocation demand point coordinates must be finite numbers.");
            }

            if (!double.IsFinite(demandPoint.Weight) || demandPoint.Weight < 0)
            {
                throw new RoutingSolveBudgetExceededException(
                    "Location allocation demand point weight must be a finite non-negative number.");
            }
        }
    }

    private static void ValidateOptionalCutoff(double? cutoff, string label)
    {
        if (cutoff is { } value && !double.IsFinite(value))
        {
            throw new RoutingSolveBudgetExceededException(
                $"{label} cutoff must be a finite number.");
        }
    }

    private static string OutboundEdgesSql(NetworkDataset dataset, RoutingTravelProfile profile)
        => $"SELECT gid AS id, source, target, {NetworkEdgeCost.ClosedWhenNull(profile.ForwardCostColumn)} AS cost, " +
           $"{NetworkEdgeCost.ClosedWhenNull(profile.ReverseCostColumn)} AS reverse_cost FROM {dataset.EdgeTable}";

    // Swap only the cost columns (not source/target as well): swapping both pairs cancels out
    // under pgRouting directed => true and leaves the original edge direction unchanged.
    internal static string ReversedEdgesSql(NetworkDataset dataset, RoutingTravelProfile profile)
        => $"SELECT gid AS id, source, target, " +
           $"{NetworkEdgeCost.ClosedWhenNull(profile.ReverseCostColumn)} AS cost, " +
           $"{NetworkEdgeCost.ClosedWhenNull(profile.ForwardCostColumn)} AS reverse_cost " +
           $"FROM {dataset.EdgeTable}";

    private static string RouteBaseEdgesSqlFor(NetworkDataset dataset, RoutingTravelProfile profile)
        => OutboundEdgesSql(dataset, profile);

    private static RoutingTravelProfile ResolveTravelProfile(NetworkDataset dataset, string? requestedProfile)
    {
        var name = string.IsNullOrWhiteSpace(requestedProfile) ? DrivingTravelMode : requestedProfile;
        var profile = dataset.TravelProfiles.FirstOrDefault(profile =>
                   string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException(
                   $"Travel profile '{name}' is not backed by network dataset '{dataset.Id}'.");
        if (!NetworkDatasetValidation.IsValidTravelProfileName(profile.Name) ||
            !NetworkDatasetValidation.IsValidColumnIdentifier(profile.ForwardCostColumn) ||
            !NetworkDatasetValidation.IsValidColumnIdentifier(profile.ReverseCostColumn))
        {
            throw new InvalidOperationException(
                $"Travel profile '{profile.Name}' contains an unsafe impedance column identifier.");
        }

        return profile;
    }

    public string Name => ProviderName;

    public const string DrivingTravelMode = "driving";

    public RoutingProviderCapabilities Capabilities { get; } = new(
        SupportsRoute: true,
        SupportsServiceArea: true,
        SupportsClosestFacility: true,
        SupportsOdCostMatrix: true,
        SupportsLocationAllocation: true)
    {
        SupportsOdStraightLines = true,

        // pgRouting honours all three barrier families by excluding the graph
        // edges each barrier geometry interacts with (see BuildBlockedEdgeFilter).
        SupportedServiceAreaImpedances = [ServiceAreaImpedance.TravelTime, ServiceAreaImpedance.Distance],

        SupportedBarrierKinds =
        [
            RouteBarrierKind.Point,
            RouteBarrierKind.Line,
            RouteBarrierKind.Polygon,
        ],

        // Single stored cost weight => driving only. The request surface accepts
        // and validates travelMode, but only this mode is genuinely routable.
        SupportedTravelModes = [DrivingTravelMode],

        // Objectives implemented over the bounded canonical cost matrix. Other
        // GSR objectives require contract inputs we do not model and remain gated.
        SupportedLocationAllocationProblemTypes =
        [
            LocationAllocationProblemType.MinimizeImpedance,
            LocationAllocationProblemType.MaximizeCoverage,
            LocationAllocationProblemType.MinimizeFacilities,
        ],
    };

    public async Task<RoutingProviderCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        var dataset = await ResolveDatasetAsync(cancellationToken).ConfigureAwait(false);
        return Capabilities with
        {
            SupportedTravelModes = dataset.TravelProfiles.Select(profile => profile.Name).ToArray(),
        };
    }

    public async Task<RouteSolveResult> SolveRouteAsync(
        RouteSolveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = RoutingTelemetry.Source.StartActivity("routing.solveRoute");
        activity?.SetTag("honua.routing.provider", ProviderName);
        activity?.SetTag("honua.routing.stops", request.Stops.Count);
        activity?.SetTag("honua.routing.in_srid", request.InSrid);
        activity?.SetTag("honua.routing.out_srid", request.OutSrid);

        try
        {
            ValidateFinitePoints(request.Stops, "Route stop");
            if (request.Stops.Count < 2)
            {
                activity?.SetTag("honua.routing.solved", false);
                return new RouteSolveResult(string.Empty, 0, 0, []);
            }

            RoutingSolveBudget.EnsureSnappedPointCount(request.Stops.Count, _maxStops, "Route");
            ValidateBarriers(request.Barriers);

            using var capacity = await _capacityLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
            var dataset = await ResolveDatasetAsync(cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.routing.dataset", dataset.Id);
            var profile = ResolveTravelProfile(dataset, request.TravelMode ?? request.TravelProfile);
            activity?.SetTag("honua.routing.travel_profile", profile.Name);

            // Resolve barrier-restricted edges first so the same exclusion set
            // applies to every leg. Empty when no barriers are supplied.
            var blockedEdgeCount = await ResolveBlockedEdgesAsync(
                session, dataset, request.Barriers, request.InSrid, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.routing.barriers", request.Barriers.Count);
            activity?.SetTag("honua.routing.blocked_edges", blockedEdgeCount);
            var edgesSql = BuildRouteEdgesSql(dataset, profile, blockedEdgeCount);

            // Snap each stop to its nearest graph vertex (input transformed from the
            // request SRID to the graph SRID 4326 before the KNN snap).
            var vertexIds = new long[request.Stops.Count];
            for (var i = 0; i < request.Stops.Count; i++)
            {
                var vertexId = await SnapToNearestVertexAsync(
                        session, dataset, request.Stops[i], request.InSrid, cancellationToken)
                    .ConfigureAwait(false);
                if (vertexId is null)
                {
                    _logger.StopNotSnapped(i);
                    activity?.SetTag("honua.routing.solved", false);
                    return new RouteSolveResult(string.Empty, 0, 0, []);
                }

                vertexIds[i] = vertexId.Value;
            }

            // Route each consecutive pair with pgr_dijkstra and collect the visited
            // (node, edge) steps in order so we can thread the geometry in traversal
            // order with correct orientation and sum the cost. A same-vertex leg is a
            // zero-cost degenerate pair (pgRouting returns no row); it must not fail
            // the rest of the route.
            var steps = new List<RouteStep>();
            var totalCost = 0.0;
            for (var i = 0; i < vertexIds.Length - 1; i++)
            {
                var leg = await SolveDijkstraLegAsync(session, edgesSql, vertexIds[i], vertexIds[i + 1], cancellationToken)
                    .ConfigureAwait(false);
                if (leg is null)
                {
                    _logger.NoRouteBetweenVertices(vertexIds[i], vertexIds[i + 1]);
                    activity?.SetTag("honua.routing.solved", false);
                    return new RouteSolveResult(string.Empty, 0, 0, []);
                }

                steps.AddRange(leg.Value.Steps);
                totalCost += leg.Value.Cost;
            }

            activity?.SetTag("honua.routing.edges", steps.Count);

            if (steps.Count == 0)
            {
                // Every leg snapped to one vertex. Emit a degenerate line so the
                // solve is a zero-cost path instead of "no route".
                var degenerate = await DegenerateSameVertexGeometryAsync(
                    session, request.Stops[0], request.InSrid, request.OutSrid, cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(degenerate))
                {
                    activity?.SetTag("honua.routing.solved", false);
                    return new RouteSolveResult(string.Empty, 0, 0, []);
                }

                var zeroMinutes = RoutingCostUnitConverter.CostToMinutes(totalCost, _costUnit);
                activity?.SetTag("honua.routing.solved", true);
                activity?.SetTag("honua.routing.length_m", 0);
                return new RouteSolveResult(
                    degenerate,
                    0,
                    zeroMinutes,
                    [new RouteDirectionStep("Route", 0, zeroMinutes, "straight")]);
            }

            var (geometryGeoJson, lengthMeters) = await MergeEdgeGeometryAsync(
                session, dataset, steps, request.OutSrid, reverseLine: false, cancellationToken).ConfigureAwait(false);

            // The raw pgRouting cost weight is converted to travel-time minutes
            // through the declared cost-unit contract (see RoutingCostUnitConverter /
            // RoutingConfiguration.CostUnit); the geodesic length is computed from the
            // geometry in meters.
            var totalTimeMinutes = RoutingCostUnitConverter.CostToMinutes(totalCost, _costUnit);
            var directions = new List<RouteDirectionStep>
            {
                new("Route", lengthMeters, totalTimeMinutes, "straight"),
            };

            var result = new RouteSolveResult(geometryGeoJson, lengthMeters, totalTimeMinutes, directions);
            activity?.SetTag("honua.routing.solved", result.Solved);
            activity?.SetTag("honua.routing.length_m", lengthMeters);
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    public async Task<ServiceAreaSolveResult> SolveServiceAreaAsync(
        ServiceAreaSolveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Breaks.Any(b => !double.IsFinite(b)))
        {
            throw new RoutingSolveBudgetExceededException(
                "Service area break values must be finite positive numbers.");
        }

        ValidateFinitePoints(request.Facilities, "Service area facility");

        var orderedBreaks = request.Breaks
            .Where(b => b > 0)
            .Distinct()
            .OrderBy(b => b)
            .ToArray();

        using var activity = RoutingTelemetry.Source.StartActivity("routing.solveServiceArea");
        activity?.SetTag("honua.routing.provider", ProviderName);
        activity?.SetTag("honua.routing.facilities", request.Facilities.Count);
        activity?.SetTag("honua.routing.breaks", orderedBreaks.Length);
        activity?.SetTag("honua.routing.travel_direction", request.TravelDirection.ToString());
        activity?.SetTag("honua.routing.in_srid", request.InSrid);
        activity?.SetTag("honua.routing.out_srid", request.OutSrid);

        try
        {
            if (orderedBreaks.Length == 0 || request.Facilities.Count == 0)
            {
                activity?.SetTag("honua.routing.solved", false);
                return new ServiceAreaSolveResult([]);
            }

            RoutingSolveBudget.EnsureSnappedPointCount(request.Facilities.Count, _maxFacilities, "Service area");
            if (orderedBreaks.Length > _maxBreaks)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"Service area break count {orderedBreaks.Length} exceeds the maximum of {_maxBreaks}.");
            }

            var maxBreakLimit = request.Impedance == ServiceAreaImpedance.Distance
                ? _maxTravelTimeAreaMeters
                : _maxTravelTimeAreaMinutes;
            if (orderedBreaks[^1] > maxBreakLimit)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"Service area break value {orderedBreaks[^1].ToString(CultureInfo.InvariantCulture)} exceeds the maximum of {maxBreakLimit.ToString(CultureInfo.InvariantCulture)}.");
            }

            RoutingSolveBudget.Ensure(
                RoutingSolveBudget.MatrixPairCount(request.Facilities.Count, orderedBreaks.Length),
                _maxSolvePairs,
                "Service area");
            ValidateBarriers(request.Barriers);

            using var capacity = await _capacityLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
            var dataset = await ResolveDatasetAsync(cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.routing.dataset", dataset.Id);
            var profile = ResolveTravelProfile(dataset, request.TravelMode);
            activity?.SetTag("honua.routing.travel_profile", profile.Name);

            // Resolve barrier-restricted edges once and exclude them from the
            // reachability graph for every facility/break.
            var blockedEdgeCount = await ResolveBlockedEdgesAsync(
                session, dataset, request.Barriers, request.InSrid, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.routing.barriers", request.Barriers.Count);
            activity?.SetTag("honua.routing.blocked_edges", blockedEdgeCount);

            // ToFacility coverage runs driving-distance over the reversed graph
            // (source/target swapped) so it computes who can reach the facility
            // within the cost cutoff; FromFacility uses the outbound graph.
            var edgesSql = ApplyBlockedEdgeFilter(ServiceAreaEdgesSql(dataset, profile, request), blockedEdgeCount);

            // Time breaks arrive in minutes and are converted to the raw cost
            // unit for the pgr_drivingDistance cutoff; distance breaks are meters.
            var breakCosts = orderedBreaks.Select(toBreak => ServiceAreaBreakCost(request, toBreak)).ToArray();
            var polygons = new List<ServiceAreaPolygon>();

            for (var facilityId = 0; facilityId < request.Facilities.Count; facilityId++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var vertexId = await SnapToNearestVertexAsync(
                        session, dataset, request.Facilities[facilityId], request.InSrid, cancellationToken)
                    .ConfigureAwait(false);
                if (vertexId is null)
                {
                    _logger.FacilityNotSnapped(facilityId);
                    continue;
                }

                // Invoke pgr_drivingDistance once per facility at max(breakCosts) and
                // build each cumulative concave hull from that single reachability tree.
                var geometries = await SolveServiceAreaRingsAsync(
                    session, dataset, vertexId.Value, breakCosts, edgesSql, request.OutSrid, cancellationToken)
                    .ConfigureAwait(false);

                for (var breakIndex = 0; breakIndex < orderedBreaks.Length && breakIndex < geometries.Length; breakIndex++)
                {
                    var geometry = geometries[breakIndex];
                    if (string.IsNullOrEmpty(geometry))
                    {
                        continue;
                    }

                    polygons.Add(new ServiceAreaPolygon(facilityId, 0, orderedBreaks[breakIndex], geometry));
                }
            }

            activity?.SetTag("honua.routing.solved", polygons.Count > 0);
            activity?.SetTag("honua.routing.polygons", polygons.Count);
            return new ServiceAreaSolveResult(polygons);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    public async Task<ClosestFacilitySolveResult> SolveClosestFacilityAsync(
        ClosestFacilitySolveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = RoutingTelemetry.Source.StartActivity("routing.solveClosestFacility");
        activity?.SetTag("honua.routing.provider", ProviderName);
        activity?.SetTag("honua.routing.incidents", request.Incidents.Count);
        activity?.SetTag("honua.routing.facilities", request.Facilities.Count);

        try
        {
            ValidateFinitePoints(request.Incidents, "Closest facility incident");
            ValidateFinitePoints(request.Facilities, "Closest facility");
            ValidateOptionalCutoff(request.Cutoff, "Closest facility");
            if (request.Incidents.Count == 0 || request.Facilities.Count == 0)
            {
                activity?.SetTag("honua.routing.solved", false);
                return new ClosestFacilitySolveResult([]);
            }

            if (request.Incidents.Count > _maxIncidents)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"Closest facility incident count {request.Incidents.Count} exceeds the maximum of {_maxIncidents}.");
            }

            if (request.Facilities.Count > _maxClosestFacilities)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"Closest facility count {request.Facilities.Count} exceeds the maximum of {_maxClosestFacilities}.");
            }

            var targetCount = Math.Max(1, request.DefaultTargetFacilityCount);
            if (targetCount > _maxClosestFacilities)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"defaultTargetFacilityCount {targetCount} exceeds the maximum of {_maxClosestFacilities}.");
            }

            RoutingSolveBudget.EnsureSnappedPointCount(
                checked(request.Incidents.Count + request.Facilities.Count),
                checked(_maxIncidents + _maxClosestFacilities),
                "Closest facility");
            RoutingSolveBudget.Ensure(
                RoutingSolveBudget.MatrixPairCount(request.Incidents.Count, request.Facilities.Count),
                _maxSolvePairs,
                "Closest facility");
            ValidateBarriers(request.Barriers);

            using var capacity = await _capacityLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
            var dataset = await ResolveDatasetAsync(cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.routing.dataset", dataset.Id);
            var profile = ResolveTravelProfile(dataset, request.TravelMode);
            activity?.SetTag("honua.routing.travel_profile", profile.Name);

            var blockedEdgeCount = await ResolveBlockedEdgesAsync(
                session, dataset, request.Barriers, request.InSrid, cancellationToken).ConfigureAwait(false);

            // ToFacility ranks by the cost incident -> facility over the outbound
            // graph; FromFacility ranks by facility -> incident, which is the cost
            // incident -> facility over the reversed graph (so the same one-to-many
            // probe from the incident vertex applies).
            var baseEdgesSql = request.Direction == ClosestFacilityTravelDirection.FromFacility
                ? ReversedEdgesSql(dataset, profile)
                : OutboundEdgesSql(dataset, profile);
            var edgesSql = ApplyBlockedEdgeFilter(baseEdgesSql, blockedEdgeCount);

            // Snap facilities once; reused across incidents. targetCount was capped above.
            var facilityVertices = await SnapAllAsync(
                session, dataset, request.Facilities, request.InSrid, cancellationToken).ConfigureAwait(false);

            var routes = new List<ClosestFacilityRoute>();
            for (var incidentId = 0; incidentId < request.Incidents.Count; incidentId++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var incidentVertex = await SnapToNearestVertexAsync(
                    session, dataset, request.Incidents[incidentId], request.InSrid, cancellationToken)
                    .ConfigureAwait(false);
                if (incidentVertex is null)
                {
                    continue;
                }

                // One-to-many cost from the incident vertex to all facility vertices.
                var destVids = facilityVertices
                    .Where(f => f.VertexId is not null)
                    .Select(f => f.VertexId!.Value)
                    .Distinct()
                    .ToArray();
                if (destVids.Length == 0)
                {
                    continue;
                }

                var costs = await OneToManyCostAsync(
                    session, edgesSql, incidentVertex.Value, destVids, cancellationToken).ConfigureAwait(false);

                // The cutoff arrives in minutes; convert it to the raw cost unit so it
                // compares against the pgRouting aggregate costs (the same cost-unit
                // contract used for the emitted route time below).
                var cutoffCost = request.Cutoff is { } cutoffMinutes
                    ? RoutingCostUnitConverter.MinutesToCost(cutoffMinutes, _costUnit)
                    : (double?)null;

                // Rank facilities by cost. Each facility maps to its snapped vertex;
                // multiple facilities may share a vertex, so resolve cost per facility.
                var ranked = facilityVertices
                    .Select((f, idx) => (FacilityId: idx, f.VertexId))
                    .Where(x => x.VertexId is not null && costs.TryGetValue(x.VertexId!.Value, out _))
                    .Select(x => (x.FacilityId, Cost: costs[x.VertexId!.Value]))
                    .Where(x => cutoffCost is not { } cutoff || x.Cost <= cutoff)
                    .OrderBy(x => x.Cost)
                    .Take(targetCount)
                    .ToList();

                var rank = 1;
                foreach (var (facilityId, cost) in ranked)
                {
                    // Materialize the route geometry for the chosen pair via a single
                    // pgr_dijkstra leg, then merge into a LineString.
                    var leg = await SolveDijkstraLegAsync(
                        session, edgesSql, incidentVertex.Value, facilityVertices[facilityId].VertexId!.Value, cancellationToken)
                        .ConfigureAwait(false);

                    var geometry = string.Empty;
                    var length = 0.0;
                    if (leg is { } legValue && legValue.Steps.Count > 0)
                    {
                        // The leg is solved from the incident over whichever graph
                        // ranked the facility, so the merged line starts at the
                        // incident. FromFacility travel runs facility -> incident;
                        // reverse the merged line so its first vertex is the facility.
                        var reverseLine = request.Direction == ClosestFacilityTravelDirection.FromFacility;
                        (geometry, length) = await MergeEdgeGeometryAsync(
                            session, dataset, legValue.Steps, request.OutSrid, reverseLine, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // Convert the raw cost impedance to travel-time minutes for the
                    // route time and its single summary direction step.
                    var costMinutes = RoutingCostUnitConverter.CostToMinutes(cost, _costUnit);
                    routes.Add(new ClosestFacilityRoute(
                        incidentId,
                        facilityId,
                        rank,
                        geometry,
                        length,
                        costMinutes,
                        [new RouteDirectionStep($"Incident {incidentId} - Facility {facilityId}", length, costMinutes, "straight")]));
                    rank++;
                }
            }

            activity?.SetTag("honua.routing.solved", routes.Count > 0);
            activity?.SetTag("honua.routing.routes", routes.Count);
            return new ClosestFacilitySolveResult(routes);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    public async Task<OdCostMatrixSolveResult> SolveOdCostMatrixAsync(
        OdCostMatrixSolveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = RoutingTelemetry.Source.StartActivity("routing.solveOdCostMatrix");
        activity?.SetTag("honua.routing.provider", ProviderName);
        activity?.SetTag("honua.routing.origins", request.Origins.Count);
        activity?.SetTag("honua.routing.destinations", request.Destinations.Count);
        activity?.SetTag("honua.routing.od_output_type", request.OutputType.ToString());
        activity?.SetTag("honua.routing.out_srid", request.OutSrid);

        try
        {
            ValidateFinitePoints(request.Origins, "OD cost matrix origin");
            ValidateFinitePoints(request.Destinations, "OD cost matrix destination");
            ValidateOptionalCutoff(request.Cutoff, "OD cost matrix");
            if (request.Origins.Count == 0 || request.Destinations.Count == 0)
            {
                activity?.SetTag("honua.routing.solved", false);
                return new OdCostMatrixSolveResult([]);
            }

            if (request.Origins.Count > _maxOrigins)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"OD cost matrix origin count {request.Origins.Count} exceeds the maximum of {_maxOrigins}.");
            }

            if (request.Destinations.Count > _maxDestinations)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"OD cost matrix destination count {request.Destinations.Count} exceeds the maximum of {_maxDestinations}.");
            }

            if (request.DestinationCount is > 0 && request.DestinationCount.Value > _maxDestinations)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"defaultTargetDestinationCount {request.DestinationCount.Value} exceeds the maximum of {_maxDestinations}.");
            }

            RoutingSolveBudget.EnsureSnappedPointCount(
                checked(request.Origins.Count + request.Destinations.Count),
                checked(_maxOrigins + _maxDestinations),
                "OD cost matrix");
            RoutingSolveBudget.Ensure(
                RoutingSolveBudget.MatrixPairCount(request.Origins.Count, request.Destinations.Count),
                _maxSolvePairs,
                "OD cost matrix");
            ValidateBarriers(request.Barriers);

            using var capacity = await _capacityLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
            var dataset = await ResolveDatasetAsync(cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.routing.dataset", dataset.Id);
            var profile = ResolveTravelProfile(dataset, request.TravelMode);
            activity?.SetTag("honua.routing.travel_profile", profile.Name);

            var blockedEdgeCount = await ResolveBlockedEdgesAsync(
                session, dataset, request.Barriers, request.InSrid, cancellationToken).ConfigureAwait(false);
            var edgesSql = ApplyBlockedEdgeFilter(OutboundEdgesSql(dataset, profile), blockedEdgeCount);

            var originVertices = await SnapAllAsync(
                session, dataset, request.Origins, request.InSrid, cancellationToken).ConfigureAwait(false);
            var destVertices = await SnapAllAsync(
                session, dataset, request.Destinations, request.InSrid, cancellationToken).ConfigureAwait(false);

            var lines = new List<OdLine>();
            for (var originId = 0; originId < originVertices.Count; originId++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var originVid = originVertices[originId].VertexId;
                if (originVid is null)
                {
                    continue;
                }

                var destVids = destVertices
                    .Where(d => d.VertexId is not null)
                    .Select(d => d.VertexId!.Value)
                    .Distinct()
                    .ToArray();
                if (destVids.Length == 0)
                {
                    continue;
                }

                var costs = await OneToManyCostAsync(
                    session, edgesSql, originVid.Value, destVids, cancellationToken).ConfigureAwait(false);

                // The cutoff arrives in minutes; convert it to the raw cost unit so it
                // compares against the pgRouting aggregate costs.
                var cutoffCost = request.Cutoff is { } cutoffMinutes
                    ? RoutingCostUnitConverter.MinutesToCost(cutoffMinutes, _costUnit)
                    : (double?)null;

                var perOrigin = new List<(int DestinationId, double Cost)>();
                for (var destId = 0; destId < destVertices.Count; destId++)
                {
                    var destVid = destVertices[destId].VertexId;
                    if (destVid is null || !costs.TryGetValue(destVid.Value, out var cost))
                    {
                        continue;
                    }

                    if (cutoffCost is { } cutoff && cost > cutoff)
                    {
                        continue;
                    }

                    perOrigin.Add((destId, cost));
                }

                var ranked = perOrigin.OrderBy(x => x.Cost).AsEnumerable();
                if (request.DestinationCount is { } k && k > 0)
                {
                    ranked = ranked.Take(k);
                }

                var rankedPairs = ranked.ToList();
                var lengths = await OneToManyLengthAsync(
                    session,
                    new OneToManyPaths(dataset, edgesSql, originVid.Value)
                    {
                        Targets = rankedPairs.Select(pair => destVertices[pair.DestinationId].VertexId!.Value).Distinct().ToArray(),
                    },
                    cancellationToken).ConfigureAwait(false);
                var rank = 1;
                foreach (var (destinationId, cost) in rankedPairs)
                {
                    // Emit the impedance in travel-time minutes (OdLine.TotalCostMinutes).
                    var costMinutes = RoutingCostUnitConverter.CostToMinutes(cost, _costUnit);
                    var lengthMeters = lengths.GetValueOrDefault(destVertices[destinationId].VertexId!.Value);
                    lines.Add(new OdLine(originId, destinationId, rank, costMinutes, lengthMeters));
                    rank++;
                }
            }

            if (request.OutputType == OdLineOutputType.StraightLines && lines.Count > 0)
            {
                var geometries = await MaterializeOdStraightLinesAsync(
                    session, request, lines, cancellationToken).ConfigureAwait(false);
                for (var index = 0; index < lines.Count; index++)
                {
                    lines[index] = lines[index] with { GeometryGeoJson = geometries[index] };
                }
            }

            activity?.SetTag("honua.routing.solved", lines.Count > 0);
            activity?.SetTag("honua.routing.lines", lines.Count);
            return new OdCostMatrixSolveResult(lines);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    private static async Task<IReadOnlyList<string>> MaterializeOdStraightLinesAsync(
        IDatabaseSession session,
        OdCostMatrixSolveRequest request,
        List<OdLine> lines,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT
                pair.ord,
                ST_AsGeoJSON(
                    ST_Transform(
                        ST_SetSRID(
                            ST_MakeLine(
                                ST_MakePoint(pair.origin_x, pair.origin_y),
                                ST_MakePoint(pair.destination_x, pair.destination_y)),
                            @in_srid),
                        @out_srid)) AS geojson
            FROM unnest(
                @origin_x::double precision[],
                @origin_y::double precision[],
                @destination_x::double precision[],
                @destination_y::double precision[])
                WITH ORDINALITY AS pair(origin_x, origin_y, destination_x, destination_y, ord)
            ORDER BY pair.ord;
            """;

        var originX = new double[lines.Count];
        var originY = new double[lines.Count];
        var destinationX = new double[lines.Count];
        var destinationY = new double[lines.Count];
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var origin = request.Origins[line.OriginId];
            var destination = request.Destinations[line.DestinationId];
            originX[index] = origin.Lon;
            originY[index] = origin.Lat;
            destinationX[index] = destination.Lon;
            destinationY[index] = destination.Lat;
        }

        var geometries = new List<string>(lines.Count);
        await foreach (var geometry in session.QueryAsync(
                           sql,
                           static row => row.IsNull(1) ? string.Empty : row.GetFieldValue<string>(1),
                           new Dictionary<string, object?>
                           {
                               ["origin_x"] = originX,
                               ["origin_y"] = originY,
                               ["destination_x"] = destinationX,
                               ["destination_y"] = destinationY,
                               ["in_srid"] = request.InSrid,
                               ["out_srid"] = request.OutSrid,
                           },
                           cancellationToken).ConfigureAwait(false))
        {
            geometries.Add(geometry);
        }

        if (geometries.Count != lines.Count || geometries.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("PostGIS did not materialize every requested OD straight line.");
        }

        return geometries;
    }

    public async Task<LocationAllocationSolveResult> SolveLocationAllocationAsync(
        LocationAllocationSolveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = RoutingTelemetry.Source.StartActivity("routing.solveLocationAllocation");
        activity?.SetTag("honua.routing.provider", ProviderName);
        activity?.SetTag("honua.routing.facilities", request.Facilities.Count);
        activity?.SetTag("honua.routing.demand_points", request.DemandPoints.Count);
        activity?.SetTag("honua.routing.problem_type", request.ProblemType.ToString());

        try
        {
            ValidateFinitePoints(request.Facilities, "Location allocation facility");
            ValidateDemandPoints(request.DemandPoints);
            ValidateOptionalCutoff(request.ImpedanceCutoff, "Location allocation");
            if (request.Facilities.Count == 0 || request.DemandPoints.Count == 0)
            {
                activity?.SetTag("honua.routing.solved", false);
                return new LocationAllocationSolveResult([], [], 0, 0);
            }

            if (request.Facilities.Count > _maxLocationAllocationFacilities)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"Location allocation facility count {request.Facilities.Count} exceeds the maximum of {_maxLocationAllocationFacilities}.");
            }

            if (request.DemandPoints.Count > _maxDemandPoints)
            {
                throw new RoutingSolveBudgetExceededException(
                    $"Location allocation demand point count {request.DemandPoints.Count} exceeds the maximum of {_maxDemandPoints}.");
            }

            RoutingSolveBudget.EnsureSnappedPointCount(
                checked(request.Facilities.Count + request.DemandPoints.Count),
                checked(_maxLocationAllocationFacilities + _maxDemandPoints),
                "Location allocation");
            RoutingSolveBudget.Ensure(
                RoutingSolveBudget.MatrixPairCount(request.Facilities.Count, request.DemandPoints.Count),
                _maxSolvePairs,
                "Location allocation");
            ValidateBarriers(request.Barriers);

            using var capacity = await _capacityLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
            var dataset = await ResolveDatasetAsync(cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.routing.dataset", dataset.Id);
            var profile = ResolveTravelProfile(dataset, request.TravelMode);
            activity?.SetTag("honua.routing.travel_profile", profile.Name);

            var blockedEdgeCount = await ResolveBlockedEdgesAsync(
                session, dataset, request.Barriers, request.InSrid, cancellationToken).ConfigureAwait(false);
            // Location-allocation evaluates travel cost FROM each candidate facility TO
            // each demand point, matching the declared "Facility to Demand" contract.
            // OneToManyCostAsync probes pgr_dijkstraCost from facilityVid to demandVids,
            // so we run over OutboundEdgesSql to preserve directed one-way streets.
            var edgesSql = ApplyBlockedEdgeFilter(OutboundEdgesSql(dataset, profile), blockedEdgeCount);

            // Build the candidate-facility × demand-point impedance matrix:
            // matrix[facility][demand] = network cost (PositiveInfinity when
            // unreachable / beyond the cutoff).
            var facilityVertices = await SnapAllAsync(
                session, dataset, request.Facilities, request.InSrid, cancellationToken).ConfigureAwait(false);
            var demandVertices = await SnapAllAsync(
                session, dataset, request.DemandPoints.Select(d => d.Location).ToList(), request.InSrid, cancellationToken)
                .ConfigureAwait(false);

            var matrix = new double[request.Facilities.Count][];
            for (var f = 0; f < request.Facilities.Count; f++)
            {
                matrix[f] = new double[request.DemandPoints.Count];
                Array.Fill(matrix[f], double.PositiveInfinity);

                var facilityVid = facilityVertices[f].VertexId;
                if (facilityVid is null)
                {
                    continue;
                }

                var demandVids = demandVertices
                    .Where(d => d.VertexId is not null)
                    .Select(d => d.VertexId!.Value)
                    .Distinct()
                    .ToArray();
                if (demandVids.Length == 0)
                {
                    continue;
                }

                var costs = await OneToManyCostAsync(
                    session, edgesSql, facilityVid.Value, demandVids, cancellationToken).ConfigureAwait(false);
                for (var d = 0; d < request.DemandPoints.Count; d++)
                {
                    var demandVid = demandVertices[d].VertexId;
                    if (demandVid is not null && costs.TryGetValue(demandVid.Value, out var cost))
                    {
                        // The solver works in travel-time minutes: it compares against
                        // the request's minute ImpedanceCutoff and emits ImpedanceMinutes,
                        // so the raw cost is converted to minutes here.
                        matrix[f][d] = RoutingCostUnitConverter.CostToMinutes(cost, _costUnit);
                    }
                }
            }

            var result = LocationAllocationSolver.Solve(request, matrix, cancellationToken);
            activity?.SetTag("honua.routing.solved", result.ChosenFacilityIds.Count > 0);
            activity?.SetTag("honua.routing.chosen_facilities", result.ChosenFacilityIds.Count);
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    private static async Task<IReadOnlyList<(RoutePoint Point, long? VertexId)>> SnapAllAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        IReadOnlyList<RoutePoint> points,
        int inSrid,
        CancellationToken cancellationToken)
    {
        var snapped = new (RoutePoint, long?)[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vertexId = await SnapToNearestVertexAsync(session, dataset, points[i], inSrid, cancellationToken)
                .ConfigureAwait(false);
            snapped[i] = (points[i], vertexId);
        }

        return snapped;
    }

    private static async Task<IReadOnlyDictionary<long, double>> OneToManyCostAsync(
        IDatabaseSession session,
        string edgesSql,
        long sourceVertex,
        long[] destinationVertices,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT end_vid, agg_cost
            FROM pgr_dijkstraCost(
                @edges_sql,
                @source, @targets, directed => true);
            """;

        // pgRouting 3.x returns no row when start = end. Drop the source from the
        // target array and seed cost 0 so a co-located facility, OD pair, or
        // demand point is reachable at cost 0 instead of missing.
        var targets = new List<long>(destinationVertices.Length);
        var includeSource = false;
        foreach (var destination in destinationVertices)
        {
            if (destination == sourceVertex)
            {
                includeSource = true;
                continue;
            }

            targets.Add(destination);
        }

        var costs = new Dictionary<long, double>();
        if (targets.Count > 0)
        {
            await foreach (var row in session.QueryAsync(
                               sql,
                               static row => (
                                   EndVid: row.GetFieldValue<long>(0),
                                   Cost: row.GetFieldValue<double>(1)),
                               new Dictionary<string, object?>
                               {
                                   ["edges_sql"] = edgesSql,
                                   ["source"] = sourceVertex,
                                   ["targets"] = targets.ToArray(),
                               },
                               cancellationToken).ConfigureAwait(false))
            {
                // pgr_dijkstraCost returns the minimum agg_cost per (start,end) pair.
                costs[row.EndVid] = row.Cost;
            }
        }

        if (includeSource)
        {
            costs.TryAdd(sourceVertex, 0);
        }

        return costs;
    }

    private sealed record OneToManyPaths(NetworkDataset Dataset, string EdgesSql, long SourceVertex)
    {
        public required long[] Targets { get; init; }
    }

    // Sums the geodesic length of the edges on each least-cost path, the same paths
    // pgr_dijkstraCost ranks; a destination at the source vertex has length 0.
    private static async Task<IReadOnlyDictionary<long, double>> OneToManyLengthAsync(
        IDatabaseSession session,
        OneToManyPaths paths,
        CancellationToken cancellationToken)
    {
        var targets = paths.Targets.Where(vertex => vertex != paths.SourceVertex).ToArray();
        var lengths = new Dictionary<long, double>();
        if (targets.Length == 0)
        {
            return lengths;
        }

        var sql = $"""
            SELECT path.end_vid, COALESCE(SUM(ST_Length(edge.the_geom::geography)), 0) AS length_m
            FROM pgr_dijkstra(@edges_sql, @source, @targets, directed => true) AS path
            JOIN {paths.Dataset.EdgeTable} edge ON edge.gid = path.edge
            GROUP BY path.end_vid;
            """;
        await foreach (var row in session.QueryAsync(
                           sql,
                           static row => (EndVid: row.GetFieldValue<long>(0), Length: row.GetFieldValue<double>(1)),
                           new Dictionary<string, object?>
                           {
                               ["edges_sql"] = paths.EdgesSql,
                               ["source"] = paths.SourceVertex,
                               ["targets"] = targets,
                           },
                           cancellationToken).ConfigureAwait(false))
        {
            lengths[row.EndVid] = row.Length;
        }

        return lengths;
    }

    private static async Task<long?> SnapToNearestVertexAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        RoutePoint point,
        int inSrid,
        CancellationToken cancellationToken)
    {
        if (!double.IsFinite(point.Lon) || !double.IsFinite(point.Lat))
        {
            throw new RoutingSolveBudgetExceededException("Point coordinates must be finite numbers.");
        }

        // KNN nearest-vertex snap using the GiST <-> operator on the dataset's vertex
        // table. The probe point is built in the request SRID then transformed to the
        // graph SRID (4326); when @in_srid = 4326 the transform is an identity no-op.
        // The vertex table name is a validated schema-qualified identifier (not a user
        // value), safe to embed. A nearest vertex beyond the snap tolerance leaves the
        // point unlocated; the distance is spherical, like the KNN ordering, so both agree.
        var sql = $"""
            SELECT id,
                ST_Distance(the_geom::geography, ST_Transform(
                    ST_SetSRID(ST_MakePoint(@lon, @lat), @in_srid), 4326)::geography, false) AS snap_distance_m
            FROM {dataset.VertexTable}
            ORDER BY the_geom::geography <-> ST_Transform(
                ST_SetSRID(ST_MakePoint(@lon, @lat), @in_srid), 4326)::geography
            LIMIT 1;
            """;

        var nearest = await session.QuerySingleOrDefaultAsync<(long VertexId, double DistanceMeters)?>(
                sql,
                static row => row.IsNull(0) ? null : (row.GetFieldValue<long>(0), row.GetFieldValue<double>(1)),
                new Dictionary<string, object?>
                {
                    ["lon"] = point.Lon,
                    ["lat"] = point.Lat,
                    ["in_srid"] = inSrid,
                },
                cancellationToken)
            .ConfigureAwait(false);

        return nearest is { DistanceMeters: <= NetworkLocateTolerance.MaximumSnapDistanceMeters } located
            ? located.VertexId
            : null;
    }

    private static async Task<(IReadOnlyList<RouteStep> Steps, double Cost)?> SolveDijkstraLegAsync(
        IDatabaseSession session,
        string edgesSql,
        long sourceVertex,
        long targetVertex,
        CancellationToken cancellationToken)
    {
        // Same snapped vertex: there is no edge to traverse. pgRouting returns no
        // row for start = end, which callers must not treat as "no route".
        if (sourceVertex == targetVertex)
        {
            return ([], 0);
        }

        // pgr_dijkstra over the ways edge table. The inner edges_sql is built by
        // BuildRouteEdgesSql from a constant base plus, when barriers matched, a
        // reference to the session temp table of blocked gids (never an inlined
        // gid list or a user string). source/target are bound parameters.
        // edge = -1 marks the synthetic final row pgr_dijkstra appends, which we
        // skip. We capture the per-step node alongside the edge so geometry can be
        // threaded in traversal order with correct orientation.
        var sql = $"""
            SELECT node, edge, cost
            FROM pgr_dijkstra(
                '{edgesSql}',
                @source, @target, directed => true)
            WHERE edge <> -1
            ORDER BY seq;
            """;

        var steps = new List<RouteStep>();
        var cost = 0.0;
        var any = false;

        await foreach (var row in session.QueryAsync(
                           sql,
                           static row => new
                           {
                               Node = row.IsNull(0) ? (long?)null : row.GetFieldValue<long>(0),
                               Edge = row.IsNull(1) ? (long?)null : row.GetFieldValue<long>(1),
                               Cost = row.IsNull(2) ? (double?)null : row.GetFieldValue<double>(2),
                           },
                           new Dictionary<string, object?>
                           {
                               ["source"] = sourceVertex,
                               ["target"] = targetVertex,
                           },
                           cancellationToken).ConfigureAwait(false))
        {
            any = true;

            if (row.Node is { } node && row.Edge is { } edge)
            {
                steps.Add(new RouteStep(node, edge));
            }

            if (row.Cost is { } rowCost)
            {
                cost += rowCost;
            }
        }

        return any ? (steps, cost) : null;
    }

    private static async Task<string> DegenerateSameVertexGeometryAsync(
        IDatabaseSession session,
        RoutePoint point,
        int inSrid,
        int outSrid,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ST_AsGeoJSON(
                ST_Transform(
                    ST_SetSRID(
                        ST_MakeLine(ST_MakePoint(@lon, @lat), ST_MakePoint(@lon, @lat)),
                        @in_srid),
                    @out_srid));
            """;

        return await session.QuerySingleOrDefaultAsync(
                sql,
                static row => row.IsNull(0) ? string.Empty : row.GetFieldValue<string>(0),
                new Dictionary<string, object?>
                {
                    ["lon"] = point.Lon,
                    ["lat"] = point.Lat,
                    ["in_srid"] = inSrid,
                    ["out_srid"] = outSrid,
                },
                cancellationToken)
            .ConfigureAwait(false) ?? string.Empty;
    }

    private static async Task<(string GeometryGeoJson, double LengthMeters)> MergeEdgeGeometryAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        IReadOnlyList<RouteStep> steps,
        int outSrid,
        bool reverseLine,
        CancellationToken cancellationToken)
    {
        // Thread the visited edge geometries into a single ordered LineString,
        // preserving traversal order via WITH ORDINALITY and orienting each edge to
        // start at its step's node (reverse when the edge's stored source is not the
        // step's node). MultiLineString edges are normalized with ST_LineMerge and
        // ST_Dump because ST_MakeLine skips MultiLineString inputs. The geodesic length
        // sums each edge's length once in meters (ST_Length over geography), which
        // stays correct across legs, multi-part edges, and revisits. Ordered parallel
        // arrays (@edge_ids, @nodes) bind as two array parameters. The edge table name
        // is a validated identifier. reverseLine flips the finished line
        // (closest-facility FromFacility) without changing length. The expression has no
        // quotes, so it stays valid inside the statement.
        var mergedLine = reverseLine
            ? "ST_Reverse(ST_MakeLine(the_geom ORDER BY ord, part_ord))"
            : "ST_MakeLine(the_geom ORDER BY ord, part_ord)";
        var sql = $"""
            WITH steps AS (
                SELECT e.gid, n.node, e.ord
                FROM unnest(@edge_ids) WITH ORDINALITY AS e(gid, ord)
                JOIN unnest(@nodes)    WITH ORDINALITY AS n(node, ord) USING (ord)
            ),
            oriented AS (
                SELECT
                    s.ord,
                    w.the_geom AS raw_geom,
                    (w.source <> s.node) AS is_reversed
                FROM steps s
                JOIN {dataset.EdgeTable} w ON w.gid = s.gid
            ),
            parts AS (
                SELECT
                    o.ord,
                    CASE WHEN o.is_reversed THEN -COALESCE(d.path[1], 1) ELSE COALESCE(d.path[1], 1) END AS part_ord,
                    CASE WHEN o.is_reversed THEN ST_Reverse(d.geom) ELSE d.geom END AS the_geom
                FROM oriented o
                CROSS JOIN LATERAL ST_Dump(ST_LineMerge(o.raw_geom)) AS d
                WHERE GeometryType(d.geom) = 'LINESTRING'
            )
            SELECT
                ST_AsGeoJSON(ST_Transform({mergedLine}, @out_srid)) AS geojson,
                COALESCE((SELECT SUM(ST_Length(raw_geom::geography)) FROM oriented), 0) AS length_m
            FROM parts;
            """;

        var result = await session.QuerySingleOrDefaultAsync<(string GeometryGeoJson, double LengthMeters)>(
                sql,
                static row => (
                    row.IsNull(0) ? string.Empty : row.GetFieldValue<string>(0),
                    row.IsNull(1) ? 0 : row.GetFieldValue<double>(1)),
                new Dictionary<string, object?>
                {
                    ["edge_ids"] = steps.Select(s => s.Edge).ToArray(),
                    ["nodes"] = steps.Select(s => s.Node).ToArray(),
                    ["out_srid"] = outSrid,
                },
                cancellationToken)
            .ConfigureAwait(false);

        return result;
    }

    private static async Task<string[]> SolveServiceAreaRingsAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        long facilityVertex,
        double[] breakCosts,
        string edgesSql,
        int outSrid,
        CancellationToken cancellationToken)
    {
        var maxBreakCost = breakCosts[^1];
        var sql = $"""
            WITH reachable AS (
                SELECT dd.node, dd.agg_cost
                FROM pgr_drivingDistance(
                    @edges_sql,
                    @facility, @max_break_cost, directed => true) AS dd
            ),
            reachable_pts AS (
                SELECT r.agg_cost, v.the_geom
                FROM reachable r
                JOIN {dataset.VertexTable} v ON v.id = r.node
            ),
            breaks AS (
                SELECT ord, break_cost
                FROM unnest(@break_costs) WITH ORDINALITY AS b(break_cost, ord)
            ),
            hulls AS (
                SELECT
                    b.ord,
                    ST_ConcaveHull(ST_Collect(p.the_geom), 0.9) AS geom
                FROM breaks b
                LEFT JOIN reachable_pts p ON p.agg_cost <= b.break_cost
                GROUP BY b.ord
            )
            SELECT json_agg(
                CASE
                    WHEN geom IS NULL THEN NULL
                    WHEN GeometryType(geom) IN ('POLYGON', 'MULTIPOLYGON')
                        THEN ST_AsGeoJSON(ST_Transform(geom, @out_srid))
                    ELSE NULL
                END
                ORDER BY ord
            )::text AS geojsons
            FROM hulls;
            """;

        var raw = await session.QuerySingleOrDefaultAsync(
                sql,
                static row => row.IsNull(0) ? string.Empty : row.GetFieldValue<string>(0),
                new Dictionary<string, object?>
                {
                    ["edges_sql"] = edgesSql,
                    ["facility"] = facilityVertex,
                    ["max_break_cost"] = maxBreakCost,
                    ["break_costs"] = breakCosts,
                    ["out_srid"] = outSrid,
                },
                cancellationToken)
            .ConfigureAwait(false) ?? string.Empty;

        return ParseServiceAreaGeometries(raw, breakCosts.Length);
    }

    private static string[] ParseServiceAreaGeometries(string raw, int breakCount)
    {
        var result = new string[breakCount];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        var trimmed = raw.TrimStart();
        if (trimmed.StartsWith('{'))
        {
            Array.Fill(result, raw);
            return result;
        }

        using var document = JsonDocument.Parse(raw);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        var index = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (index >= breakCount)
            {
                break;
            }

            result[index++] = item.ValueKind == JsonValueKind.String
                ? item.GetString() ?? string.Empty
                : string.Empty;
        }

        return result;
    }

    private const string BlockedEdgesTable = "pg_temp.honua_blocked_edges";

    private static async Task<int> ResolveBlockedEdgesAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        IReadOnlyList<RouteBarrier> barriers,
        int inSrid,
        CancellationToken cancellationToken)
    {
        if (barriers.Count == 0)
        {
            return 0;
        }

        // Per-barrier parallel arrays: GeoJSON geometry text and the integer kind
        // code (0=point, 1=line, 2=polygon). Both bind as array parameters.
        var geoJson = new string[barriers.Count];
        var kinds = new int[barriers.Count];
        for (var i = 0; i < barriers.Count; i++)
        {
            geoJson[i] = barriers[i].GeometryGeoJson;
            kinds[i] = (int)barriers[i].Kind;
        }

        // Each barrier is transformed from the request SRID to the graph SRID
        // (4326). A point barrier (kind 0) restricts the single nearest edge (KNN
        // <-> on the GiST index); a line/polygon barrier (kind 1/2) restricts every
        // edge it intersects. UNION collapses overlapping barriers.
        var insertSql = $"""
            INSERT INTO {BlockedEdgesTable} (gid)
            WITH input AS (
                SELECT
                    ST_Transform(ST_SetSRID(ST_GeomFromGeoJSON(g.geojson), @in_srid), 4326) AS geom,
                    k.kind AS kind
                FROM unnest(@geojson) WITH ORDINALITY AS g(geojson, ord)
                JOIN unnest(@kinds)   WITH ORDINALITY AS k(kind, ord) USING (ord)
            ),
            point_blocked AS (
                SELECT nearest.gid
                FROM input i
                CROSS JOIN LATERAL (
                    SELECT w.gid
                    FROM {dataset.EdgeTable} w
                    ORDER BY w.the_geom::geography <-> i.geom::geography
                    LIMIT 1
                ) AS nearest
                WHERE i.kind = 0
            ),
            shape_blocked AS (
                SELECT w.gid
                FROM {dataset.EdgeTable} w
                WHERE EXISTS (
                    SELECT 1
                    FROM input i
                    WHERE i.kind <> 0
                      AND ST_Intersects(w.the_geom, i.geom)
                )
            )
            SELECT gid FROM point_blocked
            UNION
            SELECT gid FROM shape_blocked
            ON CONFLICT (gid) DO NOTHING;
            """;

        await session.ExecuteAsync(
                $"""
                 CREATE TEMP TABLE IF NOT EXISTS {BlockedEdgesTable} (
                     gid bigint PRIMARY KEY);
                 """,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await session.ExecuteAsync(
                $"DELETE FROM {BlockedEdgesTable};",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return await session.ExecuteAsync(
                insertSql,
                new Dictionary<string, object?>
                {
                    ["geojson"] = geoJson,
                    ["kinds"] = kinds,
                    ["in_srid"] = inSrid,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static string BuildRouteEdgesSql(
        NetworkDataset dataset,
        RoutingTravelProfile profile,
        int blockedEdgeCount)
        => ApplyBlockedEdgeFilter(RouteBaseEdgesSqlFor(dataset, profile), blockedEdgeCount);

    private static string ApplyBlockedEdgeFilter(string baseEdgesSql, int blockedEdgeCount)
    {
        if (blockedEdgeCount <= 0)
        {
            return baseEdgesSql;
        }

        return $"{baseEdgesSql} WHERE gid NOT IN (SELECT gid FROM {BlockedEdgesTable})";
    }

    private readonly record struct RouteStep(long Node, long Edge);
}
