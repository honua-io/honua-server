// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Index.Strtree;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

// Inline feature collections are the inputs so the dispatcher can construct this handler in a deploy that has no Postgres.
internal sealed class ManagedSpatialJoinExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options,
    CrsMeasurementFrame? measurementFrame = null)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "analytics.spatial-join-managed";

    private readonly CrsMeasurementFrame _measurementFrame = measurementFrame ?? new CrsMeasurementFrame();

    protected override string ProcessId => HandledProcessId;

    protected override async Task<List<IFeature>> ApplyAsync(
        FeatureCollection source,
        StepInputReader inputs,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var predicate = ReadPredicate(inputs);
        var stats = ReadStatistics(inputs);

        var opts = _options.CurrentValue;
        var joinFeatures = await OverlayExecutorSupport.ReadLayerAsync(
            inputs, "join", opts.MaxArtifactBytes, opts.OutputRootDirectory, context, cancellationToken).ConfigureAwait(false);
        await OverlayExecutorSupport.AlignToInputSridAsync(joinFeatures, (source, _measurementFrame), cancellationToken).ConfigureAwait(false);

        LayerComputationBudget.EnsureTopologyWork(
            LayerComputationBudget.CountVertices(source) + LayerComputationBudget.CountVertices(joinFeatures),
            opts.MaxTopologyWork);
        var index = BuildIndex(joinFeatures, cancellationToken);
        var budget = new SpatialCandidateBudget(HandledProcessId);

        var summarize = new SummarizeContext(new JoinIndex(index, budget), predicate, stats);
        var output = new List<IFeature>(source.Count);
        foreach (var target in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Add(Summarize(target, summarize, cancellationToken));
        }

        return output;
    }

    private static STRtree<IFeature> BuildIndex(
        FeatureCollection joinFeatures,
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

    internal static Feature Summarize(
        IFeature target,
        SummarizeContext context,
        CancellationToken cancellationToken = default)
    {
        var merged = new AttributesTable();
        if (target.Attributes is not null)
        {
            foreach (var name in target.Attributes.GetNames())
            {
                merged.Add(name, target.Attributes.GetOptionalValue(name));
            }
        }

        var accumulator = new StatAccumulator(context.Stats);
        var geometry = target.Geometry;
        if (geometry is not null && !geometry.IsEmpty)
        {
            foreach (var candidate in context.Indexed.Index.Query(geometry.EnvelopeInternal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                context.Indexed.Budget?.ChargeCandidate();
                if (!Matches(candidate.Geometry, geometry, context.Predicate))
                {
                    continue;
                }

                accumulator.Add(candidate);
            }
        }

        // JOIN_COUNT is always emitted so a zero-match target is distinguishable.
        OverlayExecutorSupport.Upsert(merged, "JOIN_COUNT", accumulator.Count);
        foreach (var spec in context.Stats)
        {
            if (spec.Kind == StatKind.Count)
            {
                continue; // JOIN_COUNT already covers the match count.
            }

            var (name, value) = accumulator.Resolve(spec);
            OverlayExecutorSupport.Upsert(merged, name, value);
        }

        return new Feature(target.Geometry, merged);
    }

    private static bool Matches(NtsGeometry? joinGeometry, NtsGeometry targetGeometry, SpatialJoinPredicate predicate)
    {
        if (joinGeometry is null)
        {
            return false;
        }

        // Canonical operand order: the member name states which
        // geometry is the subject, so this stays in lockstep with the PostGIS pushdown.
        return predicate switch
        {
            SpatialJoinPredicate.JoinContainsTarget => joinGeometry.Contains(targetGeometry),
            SpatialJoinPredicate.TargetContainsJoin => targetGeometry.Contains(joinGeometry),
            _ => joinGeometry.Intersects(targetGeometry),
        };
    }

    // Wire vocabulary for this process is JOIN-SUBJECT: `contains` is the
    // point-in-polygon direction (the join geometry contains the target).
    private static SpatialJoinPredicate ReadPredicate(StepInputReader inputs)
    {
        var raw = inputs.GetOrDefault("predicate", "intersects");
        return raw.Trim().ToLowerInvariant() switch
        {
            "intersects" => SpatialJoinPredicate.Intersects,
            "contains" => SpatialJoinPredicate.JoinContainsTarget,
            "within" => SpatialJoinPredicate.TargetContainsJoin,
            _ => throw new TransformInputException(
                $"predicate '{raw}' is not supported (allowed: intersects, contains, within)"),
        };
    }

    private static List<StatSpec> ReadStatistics(StepInputReader inputs)
    {
        if (!inputs.TryGet("statistics", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var specs = new List<StatSpec>();
        // Not a .Select(...) candidate: each token goes through multi-step parsing with
        // an explicit validation throw, which reads better as an imperative loop than a
        // Select lambda with an embedded throw.
        foreach (var parts in (raw!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Select(token => token.Split(':', StringSplitOptions.TrimEntries)))
        {
            var statName = (parts.Length >= 2 ? parts[1] : parts[0]).ToLowerInvariant();
            var field = parts.Length >= 2 ? parts[0] : string.Empty;

            var kind = statName switch
            {
                "count" => StatKind.Count,
                "sum" => StatKind.Sum,
                "mean" or "avg" or "average" => StatKind.Mean,
                "min" => StatKind.Min,
                "max" => StatKind.Max,
                _ => throw new TransformInputException(
                    $"statistic '{statName}' is not supported (allowed: count, sum, mean, min, max)"),
            };

            if (kind != StatKind.Count && string.IsNullOrWhiteSpace(field))
            {
                throw new TransformInputException(
                    $"statistic '{statName}' requires a join field, e.g. 'fieldName:{statName}'");
            }

            specs.Add(new StatSpec(kind, field, OutputName(kind, field)));
        }

        return specs;
    }

    private static string OutputName(StatKind kind, string field) => kind switch
    {
        StatKind.Count => "JOIN_COUNT",
        StatKind.Sum => "SUM_" + field,
        StatKind.Mean => "MEAN_" + field,
        StatKind.Min => "MIN_" + field,
        StatKind.Max => "MAX_" + field,
        _ => field,
    };

    internal sealed record JoinIndex(STRtree<IFeature> Index, SpatialCandidateBudget? Budget = null);

    internal sealed record SummarizeContext(
        JoinIndex Indexed,
        SpatialJoinPredicate Predicate,
        IReadOnlyList<StatSpec> Stats);

    internal enum StatKind
    {
        Count,
        Sum,
        Mean,
        Min,
        Max,
    }

    internal readonly record struct StatSpec(StatKind Kind, string Field, string OutputName);

    private sealed class StatAccumulator
    {
        private readonly Dictionary<string, double> _sums = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _mins = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _maxs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _fields;

        public StatAccumulator(IReadOnlyList<StatSpec> stats)
        {
            _fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spec in stats.Where(spec => spec.Kind != StatKind.Count && !string.IsNullOrWhiteSpace(spec.Field)))
            {
                _fields.Add(spec.Field);
            }
        }

        public long Count { get; private set; }

        public void Add(IFeature joinFeature)
        {
            Count++;
            foreach (var field in _fields)
            {
                switch (StatisticsSupport.TryReadNumeric(joinFeature, field, out var numeric))
                {
                    case true:
                        _sums[field] = _sums.GetValueOrDefault(field) + numeric;
                        _counts[field] = _counts.GetValueOrDefault(field) + 1;
                        _mins[field] = _mins.TryGetValue(field, out var min) ? Math.Min(min, numeric) : numeric;
                        _maxs[field] = _maxs.TryGetValue(field, out var max) ? Math.Max(max, numeric) : numeric;
                        break;
                }
            }
        }

        public (string Name, object? Value) Resolve(StatSpec spec)
        {
            switch (spec.Kind)
            {
                case StatKind.Sum:
                    return (spec.OutputName, _sums.TryGetValue(spec.Field, out var sum) ? sum : null);
                case StatKind.Mean:
                    return (spec.OutputName,
                        _counts.TryGetValue(spec.Field, out var c) && c > 0 ? _sums[spec.Field] / c : null);
                case StatKind.Min:
                    return (spec.OutputName, _mins.TryGetValue(spec.Field, out var min) ? min : null);
                case StatKind.Max:
                    return (spec.OutputName, _maxs.TryGetValue(spec.Field, out var max) ? max : null);
                default:
                    return (spec.OutputName, Count);
            }
        }
    }
}
