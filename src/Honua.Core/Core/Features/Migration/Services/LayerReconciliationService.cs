// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class LayerReconciliationService : ILayerReconciliationService
{
    private const int MinSampleSize = 1;
    private const int MaxSampleSize = 10_000;
    private const int ComparisonPageSize = 1_000;
    private const int MaxComparisonPages = 10_000;

    // Absolute coordinate-noise epsilon used only to decide whether an extent
    // dimension/coordinate is "effectively zero"/"effectively equal" ahead of
    // the relative ExtentTolerance ratio check below (which cannot be applied
    // to a zero-width/height denominator). This is intentionally much smaller
    // than any real-world coordinate difference, so it does not weaken the
    // configured business tolerance — it only absorbs floating-point
    // round-trip noise from CRS transforms/serialization.
    private const double CoordinateEqualityEpsilon = 1e-9;

    private static bool IsEffectivelyZero(double value) => Math.Abs(value) <= CoordinateEqualityEpsilon;

    private static bool AreCoordinatesEqual(double a, double b) => Math.Abs(a - b) <= CoordinateEqualityEpsilon;

    private readonly IFeatureReader _featureReader;
    private readonly ReconciliationQueryBuilder? _queryBuilder;
    private readonly IGeometryTopologyValidator? _topologyValidator;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LayerReconciliationService> _logger;

    // A missing topology validator does not treat a WKB header as a successful repair.
    public LayerReconciliationService(
        IFeatureReader featureReader,
        TimeProvider timeProvider,
        ILogger<LayerReconciliationService> logger,
        ReconciliationQueryBuilder? queryBuilder = null,
        IGeometryTopologyValidator? topologyValidator = null)
    {
        _featureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        _queryBuilder = queryBuilder;
        _topologyValidator = topologyValidator;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MigrationReconciliationArtifact> ReconcileAsync(
        LayerReconciliationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceKind);

        var options = NormalizeOptions(request.Options);
        var startedAt = _timeProvider.GetUtcNow();
        var stopwatch = Stopwatch.StartNew();

        var reports = new List<MigrationReconciliationLayerReport>(request.Layers.Count);
        foreach (var layer in request.Layers
            .OrderBy(static l => l.SourceLayerId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            reports.Add(await ReconcileLayerAsync(layer, options, cancellationToken).ConfigureAwait(false));
        }

        var summary = BuildSummary(reports);
        var classification = AggregateClassification(reports.Select(static r => r.Classification));
        var reasons = CollectReasons(reports);

        stopwatch.Stop();
        Log.ReconciliationCompleted(
            _logger,
            request.RunId,
            request.SourceKind,
            reports.Count,
            summary.FailCount,
            summary.WarnCount,
            summary.PassCount,
            stopwatch.ElapsedMilliseconds);

        return new MigrationReconciliationArtifact
        {
            RunId = request.RunId,
            SourceKind = request.SourceKind,
            Classification = classification,
            StartedAt = startedAt,
            CompletedAt = _timeProvider.GetUtcNow(),
            Summary = summary,
            Layers = reports.ToArray(),
            Reasons = reasons,
            Options = options
        };
    }

    private async Task<MigrationReconciliationLayerReport> ReconcileLayerAsync(
        LayerReconciliationLayerInput layer,
        LayerReconciliationOptions options,
        CancellationToken cancellationToken)
    {
        if (layer.TargetHonuaLayerId is null)
        {
            return BuildSkippedReport(
                layer,
                reason: "Apply step did not produce a Honua catalog layer; reconciliation skipped.");
        }

        var targetLayerId = layer.TargetHonuaLayerId.Value;
        long? targetCount = null;
        FeatureExtent? targetExtent = null;
        FeatureExtent? comparisonExtent = null;
        QueryResult<Feature>? sample = null;
        PopulationComparisonSummary? populationSummary = null;
        string? readerFailure = null;
        var censusDisagrees = false;
        // Compile once against one target metadata snapshot; all probes use this predicate.
        var queryTask = BuildCountQueryAsync(layer, cancellationToken);

        try
        {
            // Count and extent probes are cheap aggregates; pull them up-front so we can fall back
            // to skipped probes when the target catalog itself errors out.
            targetCount = await _featureReader
                .CountAsync(targetLayerId, await queryTask.ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            readerFailure = "Target catalog count query failed; manual review required.";
            Log.ProbeFailed(_logger, layer.SourceLayerId, "count", ex);
        }

        try
        {
            if (layer.SourceHasGeometry)
            {
                targetExtent = await _featureReader
                    .GetExtentAsync(targetLayerId, await queryTask.ConfigureAwait(false), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            readerFailure ??= "Target catalog extent query failed; manual review required.";
            Log.ProbeFailed(_logger, layer.SourceLayerId, "extent", ex);
        }

        var comparisonBaseline = SelectExtentBaseline(layer, options).Baseline;
        int? geometryOutputSrid = null;
        if (targetExtent is { } observed &&
            layer.PlannedTargetSrid == observed.SpatialReference &&
            comparisonBaseline?.SpatialReferenceId is > 0 and var sourceSrid &&
            sourceSrid != observed.SpatialReference)
        {
            // Same CRS condition as the extent reprojection below. A failed transform stays a
            // probe failure; it is not counted as missing geometry.
            geometryOutputSrid = sourceSrid;
            try
            {
                // The canonical query pipeline transforms each geometry before aggregating
                // its extent. Transforming an already aggregated bbox would inflate bounds.
                comparisonExtent = await _featureReader.GetExtentAsync(
                    targetLayerId,
                    (await queryTask.ConfigureAwait(false)) with { OutputSrid = sourceSrid },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                readerFailure ??= "Target extent could not be queried in the source CRS; manual review required.";
                Log.ProbeFailed(_logger, layer.SourceLayerId, "extent-reprojection", ex);
            }
        }

        var pagePopulation = layer.SourceGeometry is not null && layer.SourceHasGeometry;
        try
        {
            if (pagePopulation)
            {
                var streamed = await StreamComparisonPopulationAsync(
                    new PopulationScanRequest(
                        targetLayerId,
                        await queryTask.ConfigureAwait(false),
                        targetCount,
                        geometryOutputSrid,
                        layer.SourceGeometry!),
                    cancellationToken).ConfigureAwait(false);
                if (streamed.PopulationUnread)
                {
                    readerFailure ??= "Target geometry comparison did not cover the filtered population; manual review required.";
                    censusDisagrees = targetCount is not null;
                }
                else
                {
                    populationSummary = streamed.Summary;
                }
            }
            else
            {
                sample = await _featureReader.QueryAsync(
                    targetLayerId,
                    (await queryTask.ConfigureAwait(false)) with
                    {
                        Limit = Math.Clamp(options.SampleSize, MinSampleSize, MaxSampleSize),
                        OutputSrid = geometryOutputSrid
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            readerFailure ??= "Target catalog sample query failed; manual review required.";
            Log.ProbeFailed(_logger, layer.SourceLayerId, "sample", ex);
        }

        var count = BuildCountProbe(layer, options, targetCount, readerFailure, censusDisagrees);
        var geometry = !layer.SourceHasGeometry
            ? new MigrationReconciliationGeometryProbe
            {
                Sampled = 0,
                Valid = 0,
                Ratio = 1d,
                Classification = MigrationReconciliationClassifications.Pass,
                Reason = "Geometry validity is not applicable: the source is an attribute-only table."
            }
            : pagePopulation
                ? BuildStreamedGeometryProbe(layer.SourceGeometry!, populationSummary, readerFailure)
                : BuildGeometryProbe(layer, sample, options, readerFailure);
        var content = targetCount == 0
            ? BuildEmptyTargetContentProbe(layer)
            : pagePopulation
                ? BuildContentProbeFromFields(
                    layer,
                    populationSummary?.TargetFields,
                    readerFailure)
                : BuildContentProbe(layer, sample, readerFailure);
        var extent = !layer.SourceHasGeometry
            ? new MigrationReconciliationExtentProbe
            {
                Source = null,
                Target = null,
                Classification = MigrationReconciliationClassifications.Pass,
                Reason = "Extent comparison is not applicable: the source is an attribute-only table."
            }
            : targetCount == 0 && layer.SourceFeatureCount == 0
                ? BuildEmptyPopulationExtentProbe(layer)
                : BuildExtentProbe(layer, targetExtent, options, readerFailure, comparisonExtent);

        return new MigrationReconciliationLayerReport
        {
            SourceLayerId = layer.SourceLayerId,
            SourceLayerName = layer.SourceLayerName,
            TargetHonuaLayerId = targetLayerId,
            Classification = AggregateClassification(
            [
                count.Classification,
                geometry.Classification,
                content.Classification,
                extent.Classification
            ]),
            Count = count,
            Geometry = geometry,
            Content = content,
            Extent = extent
        };
    }

    private async Task<FeatureQuery> BuildCountQueryAsync(LayerReconciliationLayerInput layer, CancellationToken cancellationToken)
    {
        // A dedicated import target already contains the selected population. Applying the
        // source predicate again could conceal extra rows or use source-only field names.
        if (layer.TargetContainsOnlyImportedFeatures || string.IsNullOrWhiteSpace(layer.FilterMirror))
        {
            return default;
        }

        if (_queryBuilder is null)
        {
            throw new InvalidOperationException("Reconciliation filter translation is unavailable.");
        }

        return await _queryBuilder.BuildAsync(layer, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct PopulationScanRequest(
        int TargetLayerId,
        FeatureQuery CompiledQuery,
        long? KnownPopulation,
        int? OutputSrid,
        SourceGeometryCensus Census);

    private sealed class PopulationComparisonSummary(SourceGeometryCensus census)
    {
        public HashSet<long> SeenIds { get; } = [];
        public HashSet<string> TargetFields { get; } = new(StringComparer.Ordinal);
        public HashSet<long> WellFormedUnconvertedIds { get; } = [];
        public int Sampled { get; set; }
        public int Valid { get; set; }
        public int InheritedNull { get; set; }
        public int InheritedInvalid { get; set; }
        public int Rewrites { get; set; }
        public int SampledPresent { get; set; }
        public int SampledPresentValid { get; set; }
        public int SampledLosses { get; set; }
        public bool TopologyCheckFailed { get; set; }
        public SourceGeometryCensus Census { get; } = census;
    }

    private async Task<(PopulationComparisonSummary? Summary, bool PopulationUnread)> StreamComparisonPopulationAsync(
        PopulationScanRequest request,
        CancellationToken cancellationToken)
    {
        var summary = new PopulationComparisonSummary(request.Census);
        var offset = 0;
        long total = 0;
        var freshFeatures = new List<Feature>(ComparisonPageSize);
        for (var pageIndex = 0; pageIndex < MaxComparisonPages; pageIndex++)
        {
            var page = await _featureReader.QueryAsync(
                request.TargetLayerId,
                request.CompiledQuery with
                {
                    Limit = ComparisonPageSize,
                    Offset = offset,
                    OutputSrid = request.OutputSrid
                },
                cancellationToken).ConfigureAwait(false);

            if (page.Items.IsDefaultOrEmpty)
            {
                break;
            }

            if (page.TotalCount > 0)
            {
                total = page.TotalCount;
            }

            freshFeatures.Clear();
            foreach (var feature in page.Items)
            {
                if (summary.SeenIds.Add(feature.Id))
                {
                    freshFeatures.Add(feature);
                }
            }

            // A reader that ignores offset repeats the first page. Stop only when the
            // known population is already in hand; otherwise the unread tail cannot
            // be certified, including when no count was available.
            if (freshFeatures.Count == 0)
            {
                if (request.KnownPopulation is { } repeatedExpected && summary.SeenIds.Count >= repeatedExpected)
                {
                    break;
                }

                return (null, true);
            }

            await AccumulatePopulationPageAsync(summary, freshFeatures, cancellationToken).ConfigureAwait(false);

            offset += page.Items.Length;
            if (page.HasMoreResults)
            {
                continue;
            }

            // A full page that claims to be last can still hide rows when the known
            // population is larger. A short terminal page is judged after the loop.
            if (page.Items.Length >= ComparisonPageSize
                && request.KnownPopulation is { } expectedPop
                && summary.SeenIds.Count < expectedPop)
            {
                continue;
            }

            break;
        }

        // A terminal flag does not prove the known population was read. Extra unique
        // rows, or a query total that contradicts the count, are the same disagreement.
        if (request.KnownPopulation is { } expected &&
            (summary.SeenIds.Count != expected || (total > 0 && total != expected)))
        {
            return (null, true);
        }

        return (summary, false);
    }

    private async Task AccumulatePopulationPageAsync(
        PopulationComparisonSummary summary,
        List<Feature> features,
        CancellationToken cancellationToken)
    {
        CollectAttributeKeys(features, summary.TargetFields);
        if (summary.TopologyCheckFailed)
        {
            summary.Sampled += features.Count;
            return;
        }

        var (batchValidator, batchValidity, failed) = await EvaluateBatchTopologyAsync(
            summary.Census, features, cancellationToken).ConfigureAwait(false);
        if (failed)
        {
            summary.TopologyCheckFailed = true;
            summary.Sampled += features.Count;
            return;
        }

        for (var featureIndex = 0; featureIndex < features.Count; featureIndex++)
        {
            bool? batchIsValid = batchValidator is null ? null : batchValidity[featureIndex];
            await ClassifyFeatureAgainstCensusAsync(
                new FeatureCensusCheck(summary, features[featureIndex], batchIsValid),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct FeatureCensusCheck(
        PopulationComparisonSummary Summary,
        Feature Feature,
        bool? BatchIsValid);

    private async Task<(IBatchGeometryTopologyValidator? BatchValidator, bool[] BatchValidity, bool Failed)> EvaluateBatchTopologyAsync(
        SourceGeometryCensus census,
        List<Feature> features,
        CancellationToken cancellationToken)
    {
        var batchValidator = _topologyValidator as IBatchGeometryTopologyValidator;
        var batchValidity = new bool[features.Count];
        if (batchValidator is null)
        {
            return (null, batchValidity, false);
        }

        var indexes = new List<int>();
        var wkbs = new List<byte[]>();
        for (var index = 0; index < features.Count; index++)
        {
            var feature = features[index];
            if (census.InvalidTargetFeatureIds.Contains(feature.Id) &&
                !census.AbsentTargetFeatureIds.Contains(feature.Id) &&
                !census.UnconvertedTargetFeatureIds.Contains(feature.Id) &&
                feature.Geometry is { Length: > 0 } wkb)
            {
                indexes.Add(index);
                wkbs.Add(wkb);
            }
        }

        if (wkbs.Count == 0)
        {
            return (batchValidator, batchValidity, false);
        }

        try
        {
            var topology = await batchValidator.ValidateTopologiesAsync(wkbs, cancellationToken)
                .ConfigureAwait(false);
            if (topology.Count != indexes.Count)
            {
                throw new InvalidOperationException("Topology batch returned an incomplete result set.");
            }

            for (var index = 0; index < indexes.Count; index++)
            {
                batchValidity[indexes[index]] = topology[index].IsValid;
            }

            return (batchValidator, batchValidity, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (batchValidator, batchValidity, true);
        }
    }

    private async Task ClassifyFeatureAgainstCensusAsync(
        FeatureCensusCheck check,
        CancellationToken cancellationToken)
    {
        var (summary, feature, batchIsValid) = check;
        var census = summary.Census;
        summary.Sampled++;
        var wellFormed = IsGeometryWellFormed(feature.Geometry);
        if (wellFormed)
        {
            summary.Valid++;
            if (census.UnconvertedTargetFeatureIds.Contains(feature.Id))
            {
                summary.WellFormedUnconvertedIds.Add(feature.Id);
            }
        }

        if (census.AbsentTargetFeatureIds.Contains(feature.Id))
        {
            if (wellFormed)
            {
                summary.Rewrites++;
            }
            else
            {
                summary.InheritedNull++;
            }

            return;
        }

        if (census.InvalidTargetFeatureIds.Contains(feature.Id) &&
            !census.UnconvertedTargetFeatureIds.Contains(feature.Id))
        {
            var validTopology = batchIsValid
                ?? await IsTopologicallyValidAsync(feature.Geometry, cancellationToken).ConfigureAwait(false);
            if (validTopology)
            {
                summary.Rewrites++;
            }
            else
            {
                summary.InheritedInvalid++;
            }

            return;
        }

        summary.SampledPresent++;
        if (wellFormed)
        {
            summary.SampledPresentValid++;
            return;
        }

        if (!census.UnconvertedTargetFeatureIds.Contains(feature.Id))
        {
            summary.SampledLosses++;
        }
    }

    private static MigrationReconciliationGeometryProbe BuildStreamedGeometryProbe(
        SourceGeometryCensus census,
        PopulationComparisonSummary? summary,
        string? readerFailure)
    {
        if (summary is null)
        {
            return new MigrationReconciliationGeometryProbe
            {
                Sampled = 0,
                Valid = 0,
                Ratio = 0d,
                Classification = MigrationReconciliationClassifications.Fail,
                Reason = readerFailure ?? "Target sample query returned no result; cannot inspect geometry validity."
            };
        }

        if (summary.TopologyCheckFailed)
        {
            return new MigrationReconciliationGeometryProbe
            {
                Sampled = summary.Sampled,
                Classification = MigrationReconciliationClassifications.Fail,
                Reason = "Target topology could not be verified against the source census."
            };
        }

        var unconvertedLosses = census.UnconvertedTargetFeatureIds.Count(
            targetId => !summary.WellFormedUnconvertedIds.Contains(targetId));
        var migrationLosses = unconvertedLosses + summary.SampledLosses;
        var inherited = summary.InheritedNull + summary.InheritedInvalid;
        var ratio = summary.SampledPresent == 0
            ? 1d
            : (double)summary.SampledPresentValid / summary.SampledPresent;
        var classification = migrationLosses > 0
            ? MigrationReconciliationClassifications.Fail
            : summary.Rewrites > 0
                ? MigrationReconciliationClassifications.Warn
                : MigrationReconciliationClassifications.Pass;

        return new MigrationReconciliationGeometryProbe
        {
            Sampled = summary.Sampled,
            Valid = summary.Valid,
            Ratio = ratio,
            InheritedSourceDefects = inherited,
            MigrationLosses = migrationLosses,
            SourceDefectRewrites = summary.Rewrites,
            Classification = classification,
            Reason = DescribeCensusGeometry(migrationLosses, summary.InheritedNull, summary.InheritedInvalid, summary.Rewrites)
        };
    }

    private static void CollectAttributeKeys(IReadOnlyList<Feature> features, HashSet<string> targetFields)
    {
        foreach (var feature in features)
        {
            if (feature.Attributes is null)
            {
                continue;
            }

            foreach (var key in feature.Attributes.Keys.Where(static k => !string.IsNullOrWhiteSpace(k)))
            {
                targetFields.Add(key.Trim());
            }
        }
    }

    private static MigrationReconciliationCountProbe BuildCountProbe(
        LayerReconciliationLayerInput layer,
        LayerReconciliationOptions options,
        long? targetCount,
        string? readerFailure,
        bool censusDisagrees = false)
    {
        if (censusDisagrees || (readerFailure is not null && targetCount is null))
        {
            return new MigrationReconciliationCountProbe
            {
                SourceCount = layer.SourceFeatureCount,
                TargetCount = targetCount,
                FilterMirror = layer.FilterMirror,
                Classification = MigrationReconciliationClassifications.Fail,
                Reason = readerFailure
            };
        }

        var source = layer.SourceFeatureCount;
        if (source is null)
        {
            return new MigrationReconciliationCountProbe
            {
                SourceCount = null,
                TargetCount = targetCount,
                FilterMirror = layer.FilterMirror,
                Classification = MigrationReconciliationClassifications.Warn,
                Reason = "Source did not advertise a feature count snapshot; cannot prove count parity without a baseline."
            };
        }

        var delta = (targetCount ?? 0L) - source.Value;
        if (layer.TargetContainsOnlyImportedFeatures && delta != 0L)
        {
            // Every row in a dedicated target came from the selected source population, so any
            // difference is lost or extra data; the tolerance bands do not apply.
            return new MigrationReconciliationCountProbe
            {
                SourceCount = source,
                TargetCount = targetCount,
                Delta = delta,
                DeltaRatio = source.Value == 0L ? null : Math.Abs((double)delta) / source.Value,
                FilterMirror = layer.FilterMirror,
                Classification = MigrationReconciliationClassifications.Fail,
                Reason = $"Selected source count {source.Value} differs from the import target count {targetCount}; reject the apply."
            };
        }

        if (source.Value == 0L)
        {
            return delta == 0L
                ? new MigrationReconciliationCountProbe
                {
                    SourceCount = source,
                    TargetCount = targetCount,
                    Delta = 0L,
                    DeltaRatio = 0d,
                    FilterMirror = layer.FilterMirror,
                    Classification = MigrationReconciliationClassifications.Pass
                }
                : new MigrationReconciliationCountProbe
                {
                    SourceCount = source,
                    TargetCount = targetCount,
                    Delta = delta,
                    FilterMirror = layer.FilterMirror,
                    Classification = MigrationReconciliationClassifications.Fail,
                    Reason = $"Source advertised 0 features but target reports {targetCount}; reject the apply."
                };
        }

        var ratio = Math.Abs((double)delta) / source.Value;
        var classification = ratio <= options.CountWarnRatio
            ? MigrationReconciliationClassifications.Pass
            : ratio <= options.CountFailRatio
                ? MigrationReconciliationClassifications.Warn
                : MigrationReconciliationClassifications.Fail;

        string? reason = classification switch
        {
            MigrationReconciliationClassifications.Pass => null,
            MigrationReconciliationClassifications.Warn =>
                $"Feature-count delta {delta} ({FormatPercent(ratio)}) is outside the {FormatPercent(options.CountWarnRatio)} pass band; investigate before cutover.",
            _ =>
                $"Feature-count delta {delta} ({FormatPercent(ratio)}) exceeds the {FormatPercent(options.CountFailRatio)} fail band; reject the apply."
        };

        return new MigrationReconciliationCountProbe
        {
            SourceCount = source,
            TargetCount = targetCount,
            Delta = delta,
            DeltaRatio = ratio,
            FilterMirror = layer.FilterMirror,
            Classification = classification,
            Reason = reason
        };
    }

    private static MigrationReconciliationGeometryProbe BuildGeometryProbe(
        LayerReconciliationLayerInput layer,
        QueryResult<Feature>? sample,
        LayerReconciliationOptions options,
        string? readerFailure)
    {
        if (sample is null)
        {
            return new MigrationReconciliationGeometryProbe
            {
                Sampled = 0,
                Valid = 0,
                Ratio = 0d,
                Classification = MigrationReconciliationClassifications.Fail,
                Reason = readerFailure ?? "Target sample query returned no result; cannot inspect geometry validity."
            };
        }

        var features = sample.Value.Items;
        if (features.Length == 0)
        {
            // No features to inspect — treat as pass (the count probe already records the empty
            // table). Source-side reconcile.ts uses the same "empty is healthy" convention.
            return new MigrationReconciliationGeometryProbe
            {
                Sampled = 0,
                Valid = 0,
                Ratio = 1d,
                Classification = MigrationReconciliationClassifications.Pass
            };
        }

        var valid = features.Count(static feature => IsGeometryWellFormed(feature.Geometry));

        var ratio = (double)valid / features.Length;
        var classification = ratio >= options.GeometryPassRatio
            ? MigrationReconciliationClassifications.Pass
            : ratio >= options.GeometryWarnRatio
                ? MigrationReconciliationClassifications.Warn
                : MigrationReconciliationClassifications.Fail;

        string? reason = classification == MigrationReconciliationClassifications.Pass
            ? null
            : $"Target geometry-validity ratio {FormatRatio(ratio)} is below the {FormatRatio(options.GeometryPassRatio)} pass band ({valid} of {features.Length} sampled features had a well-formed geometry).";

        return new MigrationReconciliationGeometryProbe
        {
            Sampled = features.Length,
            Valid = valid,
            Ratio = ratio,
            Classification = classification,
            Reason = reason
        };
    }

    private static string? DescribeCensusGeometry(
        int migrationLosses,
        int inheritedNull,
        int inheritedInvalid,
        int rewrites)
    {
        var inherited = inheritedNull + inheritedInvalid;
        string? reason = null;
        if (migrationLosses > 0)
        {
            reason = inherited > 0
                ? $"{migrationLosses} source geometries were lost in transfer ({inherited} inherited null or invalid source geometries were not counted as loss)."
                : $"{migrationLosses} source geometries were lost in transfer.";
        }
        else if (inheritedNull > 0 && inheritedInvalid > 0)
        {
            reason =
                $"{inheritedNull} sampled features inherited a null source geometry and {inheritedInvalid} sampled features inherited an invalid source geometry; none were lost in transfer and none were repaired.";
        }
        else if (inheritedNull > 0)
        {
            reason = $"{inheritedNull} sampled features inherited a null source geometry; none were lost in transfer and none were repaired.";
        }
        else if (inheritedInvalid > 0)
        {
            reason = $"{inheritedInvalid} sampled features inherited an invalid source geometry; none were lost in transfer and none were repaired.";
        }

        if (rewrites <= 0)
        {
            return reason;
        }

        var rewriteReason =
            $"{rewrites} target geometries differ from a null or invalid source geometry; that is not a successful repair.";
        return reason is null ? rewriteReason : reason + " " + rewriteReason;
    }

    private static string[] NormalizeSourceFieldNames(LayerReconciliationLayerInput layer)
        => layer.SourceFieldNames
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

    private static MigrationReconciliationContentProbe BuildEmptyTargetContentProbe(LayerReconciliationLayerInput layer)
        => new()
        {
            SourceFieldNames = NormalizeSourceFieldNames(layer),
            TargetFieldNames = [],
            MissingOnTarget = [],
            ExtraOnTarget = [],
            Classification = layer.SourceFeatureCount == 0
                ? MigrationReconciliationClassifications.Pass
                : MigrationReconciliationClassifications.Fail,
            Reason = layer.SourceFeatureCount switch
            {
                0 => "Source and target layers have no features, so there are no attribute keys to compare.",
                null => "Target layer has no features and the source count is unknown, so attribute keys could not be compared; confirm the source population is empty.",
                _ => "Target layer has no features while the source has features, so attribute keys could not be compared."
            }
        };

    private static MigrationReconciliationExtentProbe BuildEmptyPopulationExtentProbe(LayerReconciliationLayerInput layer)
        => new()
        {
            Source = ToExtentBox(layer.SourceExtent),
            QueriedSource = ToExtentBox(layer.QueriedSourceExtent),
            Target = null,
            Classification = MigrationReconciliationClassifications.Pass,
            Reason = "Source and target layers have no features, so there is no extent to compare."
        };

    private static MigrationReconciliationContentProbe BuildContentProbe(
        LayerReconciliationLayerInput layer,
        QueryResult<Feature>? sample,
        string? readerFailure)
    {
        var sourceFields = NormalizeSourceFieldNames(layer);

        if (sample is null)
        {
            return new MigrationReconciliationContentProbe
            {
                SourceFieldNames = sourceFields,
                TargetFieldNames = [],
                MissingOnTarget = sourceFields,
                ExtraOnTarget = [],
                Classification = sourceFields.Length == 0
                    ? MigrationReconciliationClassifications.Pass
                    : MigrationReconciliationClassifications.Fail,
                Reason = sourceFields.Length == 0
                    ? null
                    : readerFailure ?? "Target sample query returned no result; cannot inspect attribute keys."
            };
        }

        var targetFields = new HashSet<string>(StringComparer.Ordinal);
        CollectAttributeKeys(sample.Value.Items, targetFields);
        return BuildContentProbeFromFields(layer, targetFields, readerFailure);
    }

    private static MigrationReconciliationContentProbe BuildContentProbeFromFields(
        LayerReconciliationLayerInput layer,
        HashSet<string>? targetFields,
        string? readerFailure)
    {
        var sourceFields = NormalizeSourceFieldNames(layer);
        if (targetFields is null)
        {
            return new MigrationReconciliationContentProbe
            {
                SourceFieldNames = sourceFields,
                TargetFieldNames = [],
                MissingOnTarget = sourceFields,
                ExtraOnTarget = [],
                Classification = sourceFields.Length == 0
                    ? MigrationReconciliationClassifications.Pass
                    : MigrationReconciliationClassifications.Fail,
                Reason = sourceFields.Length == 0
                    ? null
                    : readerFailure ?? "Target sample query returned no result; cannot inspect attribute keys."
            };
        }

        var targetFieldArray = targetFields
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        if (sourceFields.Length == 0)
        {
            return new MigrationReconciliationContentProbe
            {
                SourceFieldNames = [],
                TargetFieldNames = targetFieldArray,
                MissingOnTarget = [],
                ExtraOnTarget = targetFieldArray,
                Classification = MigrationReconciliationClassifications.Pass,
                Reason = "Source did not advertise attribute keys; recording target attributes without comparison."
            };
        }

        var missing = sourceFields.Where(name => !targetFields.Contains(name))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
        var sourceSet = new HashSet<string>(sourceFields, StringComparer.Ordinal);
        var extra = targetFieldArray.Where(name => !sourceSet.Contains(name))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        return new MigrationReconciliationContentProbe
        {
            SourceFieldNames = sourceFields,
            TargetFieldNames = targetFieldArray,
            MissingOnTarget = missing,
            ExtraOnTarget = extra,
            Classification = missing.Length == 0
                ? MigrationReconciliationClassifications.Pass
                : MigrationReconciliationClassifications.Fail,
            Reason = missing.Length == 0
                ? null
                : $"Target is missing {missing.Length} source attribute key(s): {string.Join(", ", missing)}."
        };
    }

    private static MigrationReconciliationExtentProbe BuildExtentProbe(
        LayerReconciliationLayerInput layer,
        FeatureExtent? targetExtent,
        LayerReconciliationOptions options,
        string? readerFailure,
        FeatureExtent? comparisonExtent)
    {
        var (baseline, stale, staleReason) = SelectExtentBaseline(layer, options);
        var probe = BuildExtentProbeCore(
            layer with { SourceExtent = baseline },
            targetExtent,
            options,
            readerFailure,
            comparisonExtent);
        probe = probe with
        {
            Source = ToExtentBox(layer.SourceExtent),
            QueriedSource = ToExtentBox(layer.QueriedSourceExtent),
            AdvertisedExtentStale = stale
        };
        if (!stale || staleReason is null)
        {
            return probe;
        }

        return probe with
        {
            Classification = probe.Classification == MigrationReconciliationClassifications.Pass
                ? MigrationReconciliationClassifications.Warn
                : probe.Classification,
            Reason = probe.Reason is null ? staleReason : staleReason + " " + probe.Reason
        };
    }

    private static (BoundingBox? Baseline, bool Stale, string? Reason) SelectExtentBaseline(
        LayerReconciliationLayerInput layer,
        LayerReconciliationOptions options)
    {
        if (layer.SourceExtent is not { } advertised || layer.QueriedSourceExtent is not { } queried)
        {
            return (layer.QueriedSourceExtent ?? layer.SourceExtent, false, null);
        }

        var advertisedBox = ToExtentBox(advertised)!.Value;
        var queriedBox = ToExtentBox(queried)!.Value;
        if (advertisedBox.Srid != queriedBox.Srid)
        {
            return (
                layer.QueriedSourceExtent,
                true,
                "Queried source extent CRS does not match the advertised source extent; the target is compared with the queried extent.");
        }

        var disagreement = MeasureExtentDisagreement(advertisedBox, queriedBox);
        if (disagreement > options.ExtentTolerance)
        {
            return (
                layer.QueriedSourceExtent,
                true,
                $"Advertised source extent differs from the queried source extent by up to {FormatRatio(disagreement)} of the advertised dimension; the target is compared with the queried extent.");
        }

        return (layer.SourceExtent, false, null);
    }

    private static ExtentBox? ToExtentBox(BoundingBox? box)
        => box is { } value
            ? new ExtentBox
            {
                MinX = value.MinX,
                MinY = value.MinY,
                MaxX = value.MaxX,
                MaxY = value.MaxY,
                Srid = value.SpatialReferenceId ?? 4326
            }
            : null;

    private static double MeasureExtentDisagreement(ExtentBox left, ExtentBox right)
    {
        var width = Math.Abs(left.MaxX - left.MinX);
        var height = Math.Abs(left.MaxY - left.MinY);
        if (IsEffectivelyZero(width) && IsEffectivelyZero(height))
        {
            var matches =
                AreCoordinatesEqual(left.MinX, right.MinX) &&
                AreCoordinatesEqual(left.MinY, right.MinY) &&
                AreCoordinatesEqual(left.MaxX, right.MaxX) &&
                AreCoordinatesEqual(left.MaxY, right.MaxY);
            return matches ? 0d : double.PositiveInfinity;
        }

        var widthDenom = IsEffectivelyZero(width) ? height : width;
        var heightDenom = IsEffectivelyZero(height) ? width : height;
        var dx = Math.Max(Math.Abs(right.MinX - left.MinX), Math.Abs(right.MaxX - left.MaxX));
        var dy = Math.Max(Math.Abs(right.MinY - left.MinY), Math.Abs(right.MaxY - left.MaxY));
        return Math.Max(dx / widthDenom, dy / heightDenom);
    }

    private static MigrationReconciliationExtentProbe BuildExtentProbeCore(
        LayerReconciliationLayerInput layer,
        FeatureExtent? targetExtent,
        LayerReconciliationOptions options,
        string? readerFailure,
        FeatureExtent? comparisonExtent)
    {
        var source = layer.SourceExtent is { } s
            ? new ExtentBox
            {
                MinX = s.MinX,
                MinY = s.MinY,
                MaxX = s.MaxX,
                MaxY = s.MaxY,
                Srid = s.SpatialReferenceId ?? 4326
            }
            : (ExtentBox?)null;

        var target = targetExtent is { } t
            ? new ExtentBox
            {
                MinX = t.MinX,
                MinY = t.MinY,
                MaxX = t.MaxX,
                MaxY = t.MaxY,
                Srid = t.SpatialReference
            }
            : (ExtentBox?)null;

        if (target is null)
        {
            return new MigrationReconciliationExtentProbe
            {
                Source = source,
                Target = null,
                Classification = source is null
                    ? MigrationReconciliationClassifications.Pass
                    : MigrationReconciliationClassifications.Fail,
                Reason = source is null
                    ? null
                    : readerFailure ?? "Target catalog reported no extent for the published layer; cannot prove extent parity."
            };
        }

        if (source is null)
        {
            return new MigrationReconciliationExtentProbe
            {
                Source = null,
                Target = target,
                Classification = MigrationReconciliationClassifications.Warn,
                Reason = "Source did not advertise an extent snapshot; cannot prove extent parity without a baseline."
            };
        }

        var sourceBox = source.Value;
        var targetBox = target.Value;
        ExtentBox? comparisonTarget = null;
        if (layer.PlannedTargetSrid is { } plannedSrid && plannedSrid != targetBox.Srid)
        {
            return new MigrationReconciliationExtentProbe
            {
                Source = source,
                Target = target,
                Classification = MigrationReconciliationClassifications.Fail,
                Reason = "Target extent CRS does not match the reviewed import target CRS."
            };
        }

        if (sourceBox.Srid != targetBox.Srid)
        {
            if (layer.PlannedTargetSrid is null ||
                comparisonExtent is not { } projected || projected.SpatialReference != sourceBox.Srid)
            {
                return new MigrationReconciliationExtentProbe
                {
                    Source = source,
                    Target = target,
                    Classification = MigrationReconciliationClassifications.Fail,
                    Reason = readerFailure ?? "Different source and target CRSs require an approved reprojection and a common-CRS extent observation."
                };
            }

            targetBox = new ExtentBox
            {
                MinX = projected.MinX,
                MinY = projected.MinY,
                MaxX = projected.MaxX,
                MaxY = projected.MaxY,
                Srid = projected.SpatialReference
            };
            comparisonTarget = targetBox;
        }
        var width = Math.Abs(sourceBox.MaxX - sourceBox.MinX);
        var height = Math.Abs(sourceBox.MaxY - sourceBox.MinY);

        // Degenerate sources (point geometries) cannot use a width-relative tolerance; require an
        // exact match instead, otherwise we would always pass.
        if (IsEffectivelyZero(width) && IsEffectivelyZero(height))
        {
            var matches =
                AreCoordinatesEqual(sourceBox.MinX, targetBox.MinX) &&
                AreCoordinatesEqual(sourceBox.MinY, targetBox.MinY) &&
                AreCoordinatesEqual(sourceBox.MaxX, targetBox.MaxX) &&
                AreCoordinatesEqual(sourceBox.MaxY, targetBox.MaxY);
            return new MigrationReconciliationExtentProbe
            {
                Source = source,
                Target = target,
                ComparisonTarget = comparisonTarget,
                MaxDimensionDelta = matches ? 0d : null,
                Classification = matches
                    ? MigrationReconciliationClassifications.Pass
                    : MigrationReconciliationClassifications.Fail,
                Reason = matches
                    ? null
                    : "Degenerate source extent did not match target extent exactly."
            };
        }

        var widthDenom = IsEffectivelyZero(width) ? height : width;
        var heightDenom = IsEffectivelyZero(height) ? width : height;
        var dx = Math.Max(
            Math.Abs(targetBox.MinX - sourceBox.MinX),
            Math.Abs(targetBox.MaxX - sourceBox.MaxX));
        var dy = Math.Max(
            Math.Abs(targetBox.MinY - sourceBox.MinY),
            Math.Abs(targetBox.MaxY - sourceBox.MaxY));
        var ratio = Math.Max(dx / widthDenom, dy / heightDenom);

        var tolerance = options.ExtentTolerance;
        var warnTolerance = tolerance * 10d;
        var classification = ratio <= tolerance
            ? MigrationReconciliationClassifications.Pass
            : ratio <= warnTolerance
                ? MigrationReconciliationClassifications.Warn
                : MigrationReconciliationClassifications.Fail;

        string? reason = classification switch
        {
            MigrationReconciliationClassifications.Pass => null,
            MigrationReconciliationClassifications.Warn =>
                $"Target extent differs from source by up to {FormatRatio(ratio)} of source dimension; within reprojection tolerance band but worth a manual look.",
            _ =>
                $"Target extent differs from source by up to {FormatRatio(ratio)} of source dimension; outside the configured {FormatRatio(warnTolerance)} warn band."
        };

        return new MigrationReconciliationExtentProbe
        {
            Source = source,
            Target = target,
            ComparisonTarget = comparisonTarget,
            MaxDimensionDelta = ratio,
            Classification = classification,
            Reason = reason
        };
    }

    private static MigrationReconciliationLayerReport BuildSkippedReport(
        LayerReconciliationLayerInput layer,
        string reason) =>
        new()
        {
            SourceLayerId = layer.SourceLayerId,
            SourceLayerName = layer.SourceLayerName,
            TargetHonuaLayerId = layer.TargetHonuaLayerId,
            Classification = MigrationReconciliationClassifications.Skipped,
            Count = new MigrationReconciliationCountProbe
            {
                SourceCount = layer.SourceFeatureCount,
                TargetCount = null,
                FilterMirror = layer.FilterMirror,
                Classification = MigrationReconciliationClassifications.Skipped,
                Reason = reason
            },
            Geometry = new MigrationReconciliationGeometryProbe
            {
                Sampled = 0,
                Valid = 0,
                Ratio = 0d,
                Classification = MigrationReconciliationClassifications.Skipped,
                Reason = reason
            },
            Content = new MigrationReconciliationContentProbe
            {
                SourceFieldNames = layer.SourceFieldNames.OrderBy(static name => name, StringComparer.Ordinal).ToArray(),
                TargetFieldNames = [],
                MissingOnTarget = [],
                ExtraOnTarget = [],
                Classification = MigrationReconciliationClassifications.Skipped,
                Reason = reason
            },
            Extent = new MigrationReconciliationExtentProbe
            {
                Source = layer.SourceExtent is { } s
                    ? new ExtentBox
                    {
                        MinX = s.MinX,
                        MinY = s.MinY,
                        MaxX = s.MaxX,
                        MaxY = s.MaxY,
                        Srid = s.SpatialReferenceId ?? 4326
                    }
                    : (ExtentBox?)null,
                Target = null,
                Classification = MigrationReconciliationClassifications.Skipped,
                Reason = reason
            }
        };

    private static MigrationReconciliationSummary BuildSummary(List<MigrationReconciliationLayerReport> reports)
    {
        var passCount = 0;
        var warnCount = 0;
        var failCount = 0;
        var skippedCount = 0;
        foreach (var report in reports)
        {
            switch (report.Classification)
            {
                case MigrationReconciliationClassifications.Pass:
                    passCount++;
                    break;
                case MigrationReconciliationClassifications.Warn:
                    warnCount++;
                    break;
                case MigrationReconciliationClassifications.Fail:
                    failCount++;
                    break;
                default:
                    skippedCount++;
                    break;
            }
        }

        return new MigrationReconciliationSummary
        {
            LayerCount = reports.Count,
            PassCount = passCount,
            WarnCount = warnCount,
            FailCount = failCount,
            SkippedCount = skippedCount
        };
    }

    private static string AggregateClassification(IEnumerable<string> classifications)
    {
        var seenWarn = false;
        var seenSkipped = false;
        foreach (var classification in classifications)
        {
            switch (classification)
            {
                case MigrationReconciliationClassifications.Fail:
                    return MigrationReconciliationClassifications.Fail;
                case MigrationReconciliationClassifications.Warn:
                    seenWarn = true;
                    break;
                case MigrationReconciliationClassifications.Skipped:
                    seenSkipped = true;
                    break;
            }
        }

        if (seenWarn)
        {
            return MigrationReconciliationClassifications.Warn;
        }

        // A skip alone keeps the run aggregate at "warn" so the operator notices the unverified
        // layer; the per-report classification still reads as "skipped" so the UI can render it.
        return seenSkipped
            ? MigrationReconciliationClassifications.Warn
            : MigrationReconciliationClassifications.Pass;
    }

    private static string[] CollectReasons(IEnumerable<MigrationReconciliationLayerReport> reports) =>
        reports
            .SelectMany(static report => new[]
            {
                report.Count.Reason,
                report.Geometry.Reason,
                report.Content.Reason,
                report.Extent.Reason
            })
            .Where(static reason => !string.IsNullOrWhiteSpace(reason))
            .Select(static reason => reason!.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static reason => reason, StringComparer.Ordinal)
            .ToArray();

    private static LayerReconciliationOptions NormalizeOptions(LayerReconciliationOptions? options)
    {
        options ??= new LayerReconciliationOptions();
        return new LayerReconciliationOptions
        {
            SampleSize = Math.Clamp(options.SampleSize, MinSampleSize, MaxSampleSize),
            CountWarnRatio = Math.Max(0d, options.CountWarnRatio),
            CountFailRatio = Math.Max(options.CountWarnRatio, options.CountFailRatio),
            GeometryPassRatio = Math.Clamp(options.GeometryPassRatio, 0d, 1d),
            GeometryWarnRatio = Math.Clamp(Math.Min(options.GeometryWarnRatio, options.GeometryPassRatio), 0d, 1d),
            ExtentTolerance = Math.Max(0d, options.ExtentTolerance)
        };
    }

    private async Task<bool> IsTopologicallyValidAsync(byte[]? wkb, CancellationToken cancellationToken)
    {
        if (_topologyValidator is null || wkb is not { Length: > 0 })
        {
            return false;
        }

        try
        {
            var result = await _topologyValidator.ValidateTopologyAsync(wkb, cancellationToken).ConfigureAwait(false);
            return result.IsValid;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsGeometryWellFormed(byte[]? wkb)
    {
        if (wkb is null || wkb.Length < 5)
        {
            return false;
        }

        // First byte is byte-order (0 = big-endian, 1 = little-endian); next four bytes are the
        // geometry type. Any other byte-order value is malformed.
        return wkb[0] is 0 or 1;
    }

    private static string FormatPercent(double ratio)
        => (ratio * 100d).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private static string FormatRatio(double ratio)
        => ratio.ToString("0.###", CultureInfo.InvariantCulture);

    private static partial class Log
    {
        [LoggerMessage(8020, LogLevel.Information,
            "Layer reconciliation completed for run {RunId} ({SourceKind}): {LayerCount} layers (fail={FailCount}, warn={WarnCount}, pass={PassCount}) in {DurationMs}ms")]
        public static partial void ReconciliationCompleted(
            ILogger logger,
            string runId,
            string sourceKind,
            int layerCount,
            int failCount,
            int warnCount,
            int passCount,
            long durationMs);

        [LoggerMessage(8021, LogLevel.Warning,
            "Layer reconciliation probe '{Probe}' failed for source layer '{SourceLayerId}'")]
        public static partial void ProbeFailed(
            ILogger logger,
            string sourceLayerId,
            string probe,
            Exception exception);
    }
}
