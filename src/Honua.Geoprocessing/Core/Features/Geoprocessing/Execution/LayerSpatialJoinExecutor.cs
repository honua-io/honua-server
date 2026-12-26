// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

internal sealed class LayerSpatialJoinExecutor : LayerSourcedFeatureExecutor
{
    internal const string HandledProcessId = "analytics.spatial-join";

    internal const string JoinCountAttribute = SpatialJoinSupport.JoinCountAttribute;

    public LayerSpatialJoinExecutor(
        IServiceScopeFactory serviceScopeFactory,
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ILogger<LayerSpatialJoinExecutor> logger,
        IOptions<LimitsOptions>? limitsOptions = null)
        : base(serviceScopeFactory, options, logger, limitsOptions)
    {
    }

    protected override string ProcessId => HandledProcessId;

    private protected override int? ResolveFieldLayerId(StepInputReader inputs, DagSourceRequest request)
        => RequireLayerId(inputs, "joinLayerId");

    private protected override IEnumerable<(string Parameter, string Field)> ReadFieldReferences(StepInputReader inputs)
        => base.ReadFieldReferences(inputs).Concat(
            StatisticsSupport.ParseFieldList(inputs.GetOrDefault("carryFields", string.Empty))
                .Select(field => ("carryFields", field)));

    private protected override async Task<List<IFeature>> ApplyCoreAsync(
        LayerOpContext context,
        StepInputReader inputs,
        CancellationToken cancellationToken)
    {
        var (predicate, distance) = ReadPredicate(inputs);
        var carryFields = StatisticsSupport.ParseFieldList(inputs.GetOrDefault("carryFields", string.Empty));
        var stats = StatisticsSupport.ParseOutStatistics(inputs.GetOrDefault("outStatistics", string.Empty));
        StatisticsSupport.EnsureNoOutputCollisions(stats, [.. carryFields, JoinCountAttribute]);

        // Both layers are matched in one CRS: the target's own, or WGS 84 longitude/latitude for
        // dwithin, whose distance is metres measured on the ellipsoid for every layer CRS.
        var (targetSrid, matchSrid) = await ResolveMatchSridAsync(context, predicate, cancellationToken)
            .ConfigureAwait(false);
        var joinLayerId = RequireLayerId(inputs, "joinLayerId");
        var joinRequest = new DagSourceRequest
        {
            LayerId = joinLayerId,
            Where = ReadNonBlank(inputs, "joinWhere"),
            OutputSrid = matchSrid,
        };
        var joinFeatures = await ReadJoinLayerAsync(context.LayerSource, joinRequest, cancellationToken)
            .ConfigureAwait(false);

        LayerComputationBudget.EnsureTopologyWork(
            LayerComputationBudget.CountVertices(context.Features) + LayerComputationBudget.CountVertices(joinFeatures),
            Options.CurrentValue.MaxTopologyWork);
        var index = SpatialJoinSupport.BuildIndex(joinFeatures, cancellationToken);

        // The join itself is a Cartesian product: two per-layer-admitted but broadly
        // overlapping layers can still evaluate far more candidate pairs and carry far more
        // matched values than either input's feature count implies. The
        // enrichment.enrich executor already charges this same shared budget; this executor
        // was the one two-layer op still passing budget: null.
        var budget = new SpatialJoinSupport.MatchBudget(SpatialJoinSupport.DefaultMaxCarriedMatchValues);

        var matchTargets = matchSrid == targetSrid
            ? context.Features
            : await ReprojectTargetsToGeodeticAsync(context, targetSrid!.Value, cancellationToken).ConfigureAwait(false);
        var output = new List<IFeature>(context.Features.Count);
        for (var i = 0; i < matchTargets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The token also goes INTO the join: a single target against a broadly
            // overlapping dataset can spend a long time in the candidate loop, so checking
            // only between targets left a dismissed job running.
            var joined = SpatialJoinSupport.Join(
                matchTargets[i], index, predicate, distance, carryFields, stats, budget, matchSrid, cancellationToken);
            joined.Geometry = context.Features[i].Geometry;
            output.Add(joined);
        }

        return output;
    }

    private static async Task<IReadOnlyList<IFeature>> ReprojectTargetsToGeodeticAsync(
        LayerOpContext context,
        int targetSrid,
        CancellationToken cancellationToken)
    {
        var located = context.Features
            .Select(static feature => feature.Geometry)
            .OfType<Geometry>()
            .Where(static geometry => !geometry.IsEmpty);
        var collection = GeometryFactory.Default.CreateGeometryCollection([.. located]);
        collection.SRID = targetSrid;
        var reprojected = await GeometryReprojector.From(context.Services)
            .ReprojectAsync(collection, GeometryReprojector.GeodeticSrid, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new TransformInputException(
                $"layer CRS EPSG:{targetSrid} cannot be transformed to longitude/latitude to measure 'distance' in meters");

        var geodetic = new List<IFeature>(context.Features.Count);
        var next = 0;
        foreach (var feature in context.Features)
        {
            geodetic.Add(feature.Geometry is { IsEmpty: false }
                ? new Feature(reprojected.GetGeometryN(next++), feature.Attributes)
                : feature);
        }

        return geodetic;
    }

    // joinWhere narrows the join layer before the per-layer vertex budget and the topology
    // budget are charged, through the same parameterized where translation as the target's
    // `where`. Without it a large reference layer (a county flood map) could never be joined.
    private async Task<List<IFeature>> ReadJoinLayerAsync(
        IDagFeatureSource layerSource,
        DagSourceRequest joinRequest,
        CancellationToken cancellationToken)
    {
        var joinLayerId = joinRequest.LayerId;
        try
        {
            return await ReadLayerAsync(
                    layerSource,
                    joinRequest,
                    cancellationToken,
                    Limits.Analytics.MaxInputFeatures,
                    $"join layer {joinLayerId}",
                    Limits.Geometry.MaxVerticesPerGeometry,
                    Limits.Geometry.MaxGeometrySize,
                    Limits.Analytics.MaxInputBytes,
                    Options.CurrentValue.MaxLayerVertices)
                .ConfigureAwait(false);
        }
        catch (DagSourceSelectionException ex)
        {
            // Raised with fixed guidance for a caller-written selector or a layer that is gone; name which input it is about.
            var input = joinRequest.Where is null ? "join layer" : "joinWhere on join layer";
            throw new TransformInputException($"{input} {joinLayerId}: {ex.Message}", ex);
        }
        catch (TransformInputException ex) when (joinRequest.Where is null)
        {
            // The budget messages say "narrow the selection"; name the parameter that does it.
            throw new TransformInputException($"{ex.PublicMessage} Filter the join layer with joinWhere.", ex);
        }
    }

    private static async Task<int?> ResolveTargetSridAsync(
        LayerOpContext context,
        CancellationToken cancellationToken)
    {
        if (context.Request.OutputSrid is > 0)
        {
            return context.Request.OutputSrid;
        }

        var fromFeature = context.Features
            .Select(feature => feature.Geometry)
            .FirstOrDefault(geometry => geometry is { IsEmpty: false, SRID: > 0 })
            ?.SRID;
        if (fromFeature is > 0)
        {
            return fromFeature;
        }

        var metadata = context.Services.GetService<IMetadataV2GraphProvider>();
        if (metadata is not null && context.Request.LayerId is { } layerId)
        {
            var snapshot = await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var storageSrid = LayerDefinitionFilterScope.ResolveJobInputSrid(snapshot, layerId);
            if (storageSrid is > 0)
            {
                return storageSrid;
            }
        }

        return null;
    }

    // Wire vocabulary for this process is JOIN-SUBJECT: `contains` is the
    // point-in-polygon direction (the join/reference geometry contains the target).
    // Unchanged behavior — the mapping is now explicit about which operand leads.
    private static (SpatialJoinPredicate Predicate, double Distance) ReadPredicate(StepInputReader inputs)
    {
        var raw = inputs.GetOrDefault("predicate", "intersects").Trim().ToLowerInvariant();
        var predicate = raw switch
        {
            "" or "intersects" => SpatialJoinPredicate.Intersects,
            "contains" => SpatialJoinPredicate.JoinContainsTarget,
            "within" => SpatialJoinPredicate.TargetContainsJoin,
            "dwithin" => SpatialJoinPredicate.DWithin,
            _ => throw new TransformInputException(
                $"predicate '{raw}' is not supported (allowed: intersects, contains, within, dwithin)"),
        };

        var distance = 0d;
        if (predicate == SpatialJoinPredicate.DWithin
            && (!inputs.TryGet("distance", out var distanceRaw)
                || !double.TryParse(distanceRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out distance)
                || !double.IsFinite(distance)
                || distance <= 0))
        {
            throw new TransformInputException(
                "predicate 'dwithin' requires a finite positive 'distance' threshold");
        }

        return (predicate, distance);
    }

    private async Task<(int? TargetSrid, int? MatchSrid)> ResolveMatchSridAsync(
        LayerOpContext context,
        SpatialJoinPredicate predicate,
        CancellationToken cancellationToken)
    {
        var targetSrid = await ResolveTargetSridAsync(context, cancellationToken).ConfigureAwait(false);
        if (predicate == SpatialJoinPredicate.DWithin && targetSrid is null)
        {
            throw new TransformInputException(
                "predicate 'dwithin' requires a resolvable layer CRS to measure 'distance' in meters");
        }

        var matchSrid = predicate == SpatialJoinPredicate.DWithin
            ? GeometryReprojector.GeodeticSrid
            : targetSrid;
        return (targetSrid, matchSrid);
    }
}
