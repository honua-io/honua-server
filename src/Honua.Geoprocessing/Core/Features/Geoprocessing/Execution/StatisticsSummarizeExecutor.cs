// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class StatisticsSummarizeExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "statistics.summarize";

    protected override string ProcessId => HandledProcessId;

    protected override List<IFeature> Apply(
        FeatureCollection source,
        StepInputReader inputs,
        CancellationToken cancellationToken)
    {
        var (caseFields, stats, numericFields) = ParseValidatedInputs(inputs);

        // Preserve first-seen group order for stable output.
        var order = new List<string>();
        var groups = new Dictionary<string, GroupState>(StringComparer.Ordinal);

        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = StatisticsSupport.GroupKey(feature, caseFields);
            if (!groups.TryGetValue(key, out var state))
            {
                state = new GroupState(feature, caseFields, numericFields);
                groups.Add(key, state);
                order.Add(key);
            }

            state.Accumulate(feature, numericFields);
        }

        var output = new List<IFeature>(order.Count);
        foreach (var key in order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Add(groups[key].ToRow(caseFields, stats));
        }

        return output;
    }

    private static (List<string> CaseFields, List<StatisticsSupport.StatSpec> Stats, List<string> NumericFields) ParseValidatedInputs(
        StepInputReader inputs)
    {
        var caseFields = StatisticsSupport.ParseFieldList(inputs.GetOrDefault("caseFields", string.Empty))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (caseFields.Any(static field => string.Equals(field, "FREQUENCY", StringComparison.OrdinalIgnoreCase)))
        {
            throw new TransformInputException(
                "'caseFields' cannot contain 'FREQUENCY' because it collides with the group count column.");
        }

        var stats = StatisticsSupport.ParseStatistics(inputs.GetOrDefault("statistics", string.Empty));
        var nonCountStats = stats.Where(static spec => spec.Kind != StatisticsSupport.StatKind.Count).ToList();
        StatisticsSupport.EnsureNoDuplicateOutputNames(nonCountStats, "statistics", "field:statistic");
        StatisticsSupport.EnsureNoOutputCollisions(nonCountStats, [.. caseFields, "FREQUENCY"], ("statistics", "field:statistic"));
        return (caseFields, stats, NumericFields(stats));
    }

    private static List<string> NumericFields(IReadOnlyList<StatisticsSupport.StatSpec> stats)
    {
        var fields = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Not a .Where(...) candidate: seen.Add(spec.Field) is the dedup side effect
        // itself, so a filter predicate here would double as the mutation.
        foreach (var spec in (stats).Where(spec => spec.Kind != StatisticsSupport.StatKind.Count && seen.Add(spec.Field)))
        {
            fields.Add(spec.Field);
        }

        return fields;
    }

    private sealed class GroupState
    {
        private readonly Dictionary<string, object?> _caseValues = new(StringComparer.Ordinal);
        private readonly Dictionary<string, StatisticsSupport.FieldAccumulator> _accumulators = new(StringComparer.Ordinal);

        public GroupState(IFeature first, IReadOnlyList<string> caseFields, IReadOnlyList<string> numericFields)
        {
            foreach (var field in caseFields)
            {
                _caseValues[field] = first.Attributes is not null && first.Attributes.Exists(field)
                    ? first.Attributes.GetOptionalValue(field)
                    : null;
            }

            foreach (var field in numericFields)
            {
                _accumulators[field] = new StatisticsSupport.FieldAccumulator();
            }
        }

        public long Frequency { get; private set; }

        public void Accumulate(IFeature feature, IReadOnlyList<string> numericFields)
        {
            Frequency++;
            foreach (var field in numericFields)
            {
                switch (StatisticsSupport.TryReadNumeric(feature, field, out var value))
                {
                    case true:
                        _accumulators[field].Add(value);
                        break;
                }
            }
        }

        public Feature ToRow(IReadOnlyList<string> caseFields, IReadOnlyList<StatisticsSupport.StatSpec> stats)
        {
            var values = new List<(string, object?)>();
            foreach (var field in caseFields)
            {
                values.Add((field, _caseValues[field]));
            }

            values.Add(("FREQUENCY", Frequency));

            foreach (var spec in stats)
            {
                if (spec.Kind == StatisticsSupport.StatKind.Count)
                {
                    continue; // FREQUENCY already covers the group count.
                }

                values.Add((spec.OutputName, _accumulators[spec.Field].Resolve(spec.Kind)));
            }

            return OverlayExecutorSupport.TableRow(values);
        }
    }
}
