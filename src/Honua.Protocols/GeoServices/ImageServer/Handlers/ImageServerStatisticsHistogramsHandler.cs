// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerStatisticsHistogramsHandler
{
    private const int MaxBinCount = 1024;

    private const int DefaultBinCount = 256;

    private static readonly string[] CogUnappliedParameters = ["geometry", "renderingRule", "mosaicRule", "time"];

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly ILogger<ImageServerStatisticsHistogramsHandler> _logger;

    public ImageServerStatisticsHistogramsHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        ILogger<ImageServerStatisticsHistogramsHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IResult> ComputeAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
        => ComputeAsync(context, new StatisticsRequest { LayerId = layerId, Values = values }, cancellationToken);

    public Task<IResult> ComputeAsync(HttpContext context, StatisticsRequest request, CancellationToken cancellationToken)
        => ComputeCoreAsync(context, request, StatisticsResponseKind.StatisticsAndHistograms, cancellationToken);

    public Task<IResult> ComputeHistogramsAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
        => ComputeHistogramsAsync(context, new StatisticsRequest { LayerId = layerId, Values = values }, cancellationToken);

    public Task<IResult> ComputeHistogramsAsync(HttpContext context, StatisticsRequest request, CancellationToken cancellationToken)
        => ComputeCoreAsync(context, request, StatisticsResponseKind.HistogramsOnly, cancellationToken);

    private async Task<IResult> ComputeCoreAsync(
        HttpContext context,
        StatisticsRequest request,
        StatisticsResponseKind kind,
        CancellationToken cancellationToken)
    {
        var (layerId, values, histogramsOnly) = (request.LayerId, request.Values, kind == StatisticsResponseKind.HistogramsOnly);
        var operationName = histogramsOnly ? "compute-histograms" : "compute-statistics-histograms";
        using var scope = HonuaTelemetryScope.StartFeature(
            operationName,
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, operationName);

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            if (!IsSupportedFormat(ImageServerRequestValues.GetString(values, "f")))
            {
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, "Unsupported format");
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Only JSON format is supported. Use f=json or f=pjson.");
            }

            if (!TryParseBinCount(ImageServerRequestValues.GetString(values, "histogramParameters"), out var binCount, out var binError))
            {
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, binError ?? "Invalid histogramParameters");
                return StandardErrorHelpers.CreateBadRequest(context, binError ?? "Invalid histogramParameters.");
            }

            // Per GSR ImageServer spec, rasterIds selects raster catalog object IDs (long).
            // Band selection is done via the optional bandIds extension parameter, 0-based like
            // exportImage bandIds and shifted to the raster store's 1-based bands.
            if (!ImageServerCatalogIdParser.TryParseRasterIds(ImageServerRequestValues.GetString(values, "rasterIds"), out var rasterIds, out var rasterIdsError))
            {
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, rasterIdsError ?? "Invalid rasterIds");
                return StandardErrorHelpers.CreateBadRequest(context, rasterIdsError ?? "Invalid rasterIds.");
            }

            if (!ImageServerCatalogIdParser.TryParseBandIds(ImageServerRequestValues.GetString(values, "bandIds"), out var bands, out var bandIdsError))
            {
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, bandIdsError ?? "Invalid bandIds");
                return StandardErrorHelpers.CreateBadRequest(context, bandIdsError ?? "Invalid bandIds.");
            }

            rasterIds = DeduplicatePreservingOrder(rasterIds);
            bands = DeduplicatePreservingOrder(bands);

            if (!ImageServerMosaicHelpers.TryParseTime(ImageServerRequestValues.GetString(values, "time"), out var timestamp, out var timeStart, out var timeError))
            {
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, timeError ?? "Invalid time");
                return StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time.");
            }

            var editionError = ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart);
            if (editionError != null)
            {
                return editionError;
            }

            // A renderingRule applies the same clip/stretch/colormap chain exportImage/identify
            // execute to the pixels BEFORE statistics/histograms are computed, so the reported
            // per-band values describe the rendered output. Omitting renderingRule
            // preserves the raw-source statistics contract. Unsupported chains surface 400/501
            // exactly as on exportImage.
            RasterIdentifyRendering? rendering = null;
            var rawRenderingRule = ImageServerRequestValues.GetString(values, "renderingRule");
            if (!string.IsNullOrWhiteSpace(rawRenderingRule) &&
                !TryMapRenderingRule(rawRenderingRule, out rendering, out var renderingError, out var notImplemented))
            {
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, renderingError ?? "Invalid renderingRule");
                return notImplemented
                    ? StandardErrorHelpers.CreateNotImplemented(context, renderingError ?? "renderingRule is not implemented.")
                    : StandardErrorHelpers.CreateBadRequest(context, renderingError ?? "renderingRule is not supported.");
            }

            // Raster selection uses the AOI bounding envelope. Pixel statistics use the
            // polygon itself when the AOI has rings, so a triangle is not analysed as its
            // bounding rectangle.
            byte[]? selectionGeometry = null;
            byte[]? clipGeometry = null;
            int? selectionSrid = null;
            ImageServerGeometryHelpers.GeometryEnvelope? aoiEnvelope = null;
            var rawGeometry = ImageServerRequestValues.GetString(values, "geometry");
            if (!string.IsNullOrWhiteSpace(rawGeometry))
            {
                if (!ImageServerGeometryHelpers.TryGetEnvelope(rawGeometry, out var aoi, out var geometryError))
                {
                    ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, geometryError ?? "Invalid geometry");
                    return StandardErrorHelpers.CreateBadRequest(context, geometryError ?? "Invalid geometry.");
                }

                if (!ImageServerGeometryHelpers.TryCreatePolygonClipGeometry(
                        rawGeometry,
                        ImageServerRequestValues.GetString(values, "geometryType"),
                        out clipGeometry,
                        out var clipError))
                {
                    ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, clipError ?? "Invalid geometry");
                    return StandardErrorHelpers.CreateBadRequest(context, clipError ?? "Invalid geometry.");
                }

                aoiEnvelope = aoi;
                selectionGeometry = ImageServerMosaicHelpers.CreateEnvelopeGeometry(aoi.XMin, aoi.YMin, aoi.XMax, aoi.YMax);
                clipGeometry ??= selectionGeometry;
                selectionSrid = aoi.Srid;
            }

            var cogCall = new CogStatisticsCall(layerId, new ImageServerCogStatisticsRequest(new(snapshot, resolved.Publication, []), bands, binCount) { Unsupported = CogUnsupported(values) }, kind);

            // REST requires an AOI geometry except on a COG-only layer, which has no catalog to clip.
            if (selectionGeometry is null && request.Aoi == StatisticsAoi.Required)
            {
                var isCatalog = rasterIds is { Length: > 0 } || await _rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken).ConfigureAwait(false) is not null;
                var cogAnswer = isCatalog ? null : await TryAnswerFromCogsAsync(context, cogCall, cancellationToken).ConfigureAwait(false);
                return cogAnswer ?? GeometryRequired(context, layerId);
            }

            // Parse before selection so a lock, an unsupported where, or an unsupported
            // method constrains the rasters the same way exportImage and identify do.
            var rawMosaicRule = ImageServerRequestValues.GetString(values, "mosaicRule");
            if (!ImageServerMosaicRule.TryParse(rawMosaicRule, out var mosaicRule, out var mosaicError, out var mosaicNotImplemented))
            {
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, mosaicError);
                return mosaicNotImplemented
                    ? StandardErrorHelpers.CreateNotImplemented(context, mosaicError)
                    : StandardErrorHelpers.CreateBadRequest(context, mosaicError);
            }

            if (await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
                    context,
                    resolved.Resource,
                    (timestamp, timeStart, mosaicRule),
                    "Statistics query references a masked catalog field.",
                    cancellationToken).ConfigureAwait(false) is { } maskError)
            {
                return maskError;
            }

            var isLockRaster = mosaicRule.Method == MosaicMethod.LockRaster;

            // Resolve the catalog rasters to analyse. When rasterIds is omitted we fall back to the
            // selected layer mosaic instead of arbitrarily picking the newest raster.
            var targetRasters = new List<RasterInfo>();
            if (rasterIds is { Length: > 0 })
            {
                if (ValidateRequestedRasterIdCount(context, operationName, rasterIds.Length, bands?.Length ?? 1) is { } preLookupRefusal)
                {
                    return preLookupRefusal;
                }

                foreach (var id in rasterIds)
                {
                    var info = await _rasterStore.GetRasterInfoAsync(layerId, id, cancellationToken);
                    if (info is null)
                    {
                        ImageServerLog.InvalidStatisticsHistogramsParameters(
                            _logger,
                            layerId,
                            $"rasterId {id} not found");
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            $"rasterId '{id}' not found in layer.");
                    }

                    targetRasters.Add(info.Value);
                }
            }
            else
            {
                var selected = await _rasterStore.QueryRastersAsync(
                    layerId,
                    new RasterSelectionQuery
                    {
                        Timestamp = isLockRaster ? null : timestamp,
                        TimeStart = isLockRaster ? null : timeStart,
                        Geometry = selectionGeometry,
                        GeometrySrid = selectionSrid,
                    },
                    cancellationToken);
                if (selected.Length == 0)
                {
                    return await TryAnswerFromCogsAsync(context, cogCall, cancellationToken).ConfigureAwait(false) ?? NoRastersFound(context, layerId);
                }

                targetRasters.AddRange(selected);
            }

            targetRasters = mosaicRule.RestrictToLockedRasters(targetRasters).ToList();
            if (targetRasters.Count == 0)
            {
                ImageServerLog.NoRastersFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer.");
            }

            if (targetRasters.Count > 1 &&
                (mosaicRule.Method == MosaicMethod.Unsupported ||
                 mosaicRule.ToOrdering() != RasterMosaicOrdering.AcquisitionNewest ||
                 mosaicRule.ToAttributeSort() is not null))
            {
                const string unsupportedMessage = "mosaicRule mosaicMethod ordering is not implemented for statistics and histograms.";
                ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, unsupportedMessage);
                return StandardErrorHelpers.CreateNotImplemented(context, unsupportedMessage);
            }

            var mergeStrategy = mosaicRule.Operation
                ?? ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null);
            var statisticsList = new List<BandStatistic>();
            var histogramsList = new List<BandHistogram>();

            // When an AOI geometry is supplied, analyse only the pixels inside the clip
            // geometry (the polygon when one was supplied, otherwise its envelope).
            var hasAoi = clipGeometry is not null;

            var (admissionLease, heavyLease, admissionRefusal) = await TryAcquireStatisticsLeasesAsync(
                context,
                operationName,
                targetRasters,
                bands,
                aoiEnvelope,
                hasAoi,
                rendering is not null,
                cancellationToken).ConfigureAwait(false);
            if (admissionRefusal is not null)
            {
                return admissionRefusal;
            }

            using var admissionLeaseScope = admissionLease;
            using var heavyLeaseScope = heavyLease;
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budgetCts.CancelAfter(ImageServerStatisticsBudget.Timeout);
            var queryToken = budgetCts.Token;

            try
            {
                if ((rasterIds is null or { Length: 0 }) && targetRasters.Count > 1)
                {
                    var mosaicIds = targetRasters.Select(r => r.Id).ToArray();
                    var statistics = histogramsOnly
                        ? Array.Empty<RasterStatistics>()
                        : hasAoi
                            ? await _rasterStore.GetClippedMosaicStatisticsAsync(layerId, mosaicIds, mergeStrategy, clipGeometry!, selectionSrid, bands, rendering, queryToken)
                            : await _rasterStore.GetMosaicStatisticsAsync(layerId, mosaicIds, mergeStrategy, bands, rendering, queryToken);
                    var histograms = hasAoi
                        ? await _rasterStore.GetClippedMosaicHistogramsAsync(layerId, mosaicIds, mergeStrategy, clipGeometry!, selectionSrid, bands, binCount, rendering, queryToken)
                        : await _rasterStore.GetMosaicHistogramsAsync(layerId, mosaicIds, mergeStrategy, bands, binCount, rendering, queryToken);
                    AppendAlignedBandResults(statisticsList, histogramsList, bands, statistics, histograms);
                }
                else
                {
                    foreach (var raster in targetRasters)
                    {
                        var statistics = histogramsOnly
                            ? Array.Empty<RasterStatistics>()
                            : hasAoi
                                ? await _rasterStore.GetClippedStatisticsAsync(layerId, raster.Id, clipGeometry!, selectionSrid, bands, rendering, queryToken)
                                : await _rasterStore.GetStatisticsAsync(layerId, raster.Id, bands, rendering, queryToken);
                        var histograms = hasAoi
                            ? await _rasterStore.GetClippedHistogramsAsync(layerId, raster.Id, clipGeometry!, selectionSrid, bands, binCount, rendering, queryToken)
                            : await _rasterStore.GetHistogramsAsync(layerId, raster.Id, bands, binCount, rendering, queryToken);

                        // The store implementations do not guarantee a shared band order:
                        // GetStatisticsAsync streams cached rows in DB ascending order while
                        // GetHistogramsAsync preserves the caller-supplied band order. Index both
                        // sets by band number and emit them in a single canonical order so the
                        // parallel statistics/histograms arrays in the response stay aligned.
                        AppendAlignedBandResults(statisticsList, histogramsList, bands, statistics, histograms);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budgetCts.IsCancellationRequested)
            {
                ImageServerLog.StatisticsComputeBudgetExceeded(_logger, layerId, ImageServerStatisticsBudget.Timeout.TotalSeconds);
                return StandardErrorHelpers.CreateServiceUnavailable(
                    context,
                    "Statistics computation exceeded the synchronous time budget.",
                    retryable: true);
            }

            var reportedCount = histogramsOnly ? histogramsList.Count : statisticsList.Count;
            ImageServerLog.StatisticsHistogramsComputed(_logger, layerId, reportedCount);
            scope.SetSuccess(reportedCount);
            return new BandResults(statisticsList, histogramsList, kind).ToResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.StatisticsHistogramsFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while computing statistics and histograms.");
        }
    }

    // A layer whose imagery is only registered COGs answers from the COGs' overviews; null for any
    // other layer, which keeps the caller's answer.
    private async Task<IResult?> TryAnswerFromCogsAsync(HttpContext context, CogStatisticsCall call, CancellationToken cancellationToken)
    {
        var cogs = await ImageServerCogStatistics.TryComputeAsync(context, call.Request, cancellationToken).ConfigureAwait(false);
        if (cogs is null)
        {
            return null;
        }

        if (cogs.Refusal is { } refusal)
        {
            return refusal;
        }

        var results = new BandResults([], [], call.Kind);
        AppendAlignedBandResults(results.Statistics, results.Histograms, call.Request.Bands, cogs.Statistics, cogs.Histograms);
        ImageServerLog.StatisticsHistogramsComputed(_logger, call.LayerId, results.Statistics.Count);
        return results.ToResult();
    }

    private IResult NoRastersFound(HttpContext context, int layerId)
    {
        ImageServerLog.NoRastersFound(_logger, layerId);
        return StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer.");
    }

    private IResult GeometryRequired(HttpContext context, int layerId)
    {
        ImageServerLog.InvalidStatisticsHistogramsParameters(_logger, layerId, "geometry is required");
        return StandardErrorHelpers.CreateBadRequest(context, "geometry is required.");
    }

    // The COG path reads whole overviews of every registered COG with no rendering.
    internal static string? CogUnsupported(IReadOnlyDictionary<string, StringValues> values)
    {
        var applied = CogUnappliedParameters
            .Where(name => !string.IsNullOrWhiteSpace(ImageServerRequestValues.GetString(values, name)))
            .ToArray();
        return applied.Length == 0
            ? null
            : $"{string.Join(", ", applied)} {(applied.Length == 1 ? "is" : "are")} not applied to cloud COG layers; their statistics describe every registered COG.";
    }

    private enum StatisticsResponseKind
    {
        StatisticsAndHistograms,
        HistogramsOnly,
    }

    private sealed record CogStatisticsCall(int LayerId, ImageServerCogStatisticsRequest Request, StatisticsResponseKind Kind);

    private sealed record BandResults(List<BandStatistic> Statistics, List<BandHistogram> Histograms, StatisticsResponseKind Kind)
    {
        public IResult ToResult()
            => Kind == StatisticsResponseKind.HistogramsOnly
                ? Results.Json(
                    new ComputeHistogramsResponse { Histograms = Histograms.ToArray() },
                    ImageServerJsonContext.Default.ComputeHistogramsResponse)
                : Results.Json(
                    new ComputeStatisticsHistogramsResponse { Statistics = Statistics.ToArray(), Histograms = Histograms.ToArray() },
                    ImageServerJsonContext.Default.ComputeStatisticsHistogramsResponse);
    }

    private static void AppendAlignedBandResults(
        List<BandStatistic> statisticsList,
        List<BandHistogram> histogramsList,
        int[]? requestedBands,
        RasterStatistics[] statistics,
        RasterHistogram[] histograms)
    {
        var statsByBand = new Dictionary<int, RasterStatistics>(statistics.Length);
        foreach (var s in statistics)
        {
            statsByBand[s.Band] = s;
        }

        var histByBand = new Dictionary<int, RasterHistogram>(histograms.Length);
        foreach (var h in histograms)
        {
            histByBand[h.Band] = h;
        }

        var orderedBands = new List<int>(Math.Max(requestedBands?.Length ?? 0, statistics.Length + histograms.Length));
        var seen = new HashSet<int>();

        if (requestedBands is { Length: > 0 })
        {
            orderedBands.AddRange(requestedBands.Where(band => seen.Add(band)));
        }

        orderedBands.AddRange(statistics.Select(s => s.Band).Where(band => seen.Add(band)));

        orderedBands.AddRange(histograms.Select(h => h.Band).Where(band => seen.Add(band)));

        foreach (var band in orderedBands)
        {
            // Drop bands the store filtered out from both sides (e.g. caller asked for a band
            // the raster does not have on either pipeline). When a band is present on only one
            // side we still emit it and zero-fill the missing side below, so the parallel
            // statistics[]/histograms[] arrays stay index-aligned.
            var hasStats = statsByBand.TryGetValue(band, out var s);
            var hasHist = histByBand.TryGetValue(band, out var h);
            if (!hasStats && !hasHist)
            {
                continue;
            }

            statisticsList.Add(hasStats
                ? new BandStatistic
                {
                    Min = s.MinValue is { } min && double.IsFinite(min) ? min : 0,
                    Max = s.MaxValue is { } max && double.IsFinite(max) ? max : 0,
                    Mean = s.MeanValue is { } mean && double.IsFinite(mean) ? mean : 0,
                    StandardDeviation = s.StandardDeviation is { } std && double.IsFinite(std) ? std : 0,
                    Count = s.ValidPixelCount,
                }
                : new BandStatistic());

            histogramsList.Add(hasHist
                ? ImageServerHistogramProjection.Project(h)
                : new BandHistogram { Counts = Array.Empty<long>() });
        }
    }

    private static bool TryParseBinCount(string? raw, out int binCount, out string? error)
    {
        binCount = DefaultBinCount;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        // histogramParameters is a JSON document like {"size": 64} per GSR spec.
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                error = "histogramParameters must be a JSON object.";
                return false;
            }

            if (!document.RootElement.TryGetProperty("size", out var sizeElement))
            {
                return true;
            }

            if (sizeElement.ValueKind == System.Text.Json.JsonValueKind.Number &&
                sizeElement.TryGetInt32(out var size))
            {
                if (size <= 0)
                {
                    error = "histogramParameters.size must be a positive integer.";
                    return false;
                }
                binCount = Math.Min(size, MaxBinCount);
                return true;
            }

            error = "histogramParameters.size must be a positive integer.";
            return false;
        }
        catch (System.Text.Json.JsonException)
        {
            error = "histogramParameters must be valid JSON.";
            return false;
        }
    }


    private static T[]? DeduplicatePreservingOrder<T>(T[]? values)
    {
        if (values is null or { Length: <= 1 })
        {
            return values;
        }

        var seen = new HashSet<T>(values.Length);
        var distinct = new List<T>(values.Length);
        foreach (var value in values)
        {
            if (seen.Add(value))
            {
                distinct.Add(value);
            }
        }

        return distinct.Count == values.Length ? values : distinct.ToArray();
    }

    private static IResult? ValidateRequestedRasterIdCount(
        HttpContext context,
        string operationName,
        int rasterIdCount,
        int bandCount)
    {
        var policy = context.RequestServices.GetService<IRasterAdmissionPolicy>();
        if (policy is not null)
        {
            var preEstimate = RasterAdmissionHttpResults.EnrichFromHttpContext(
                context,
                new RasterWorkEstimate
                {
                    Surface = RasterSurface.ImageServer,
                    Operation = operationName,
                    Sources = rasterIdCount,
                    Bands = Math.Max(1, bandCount),
                });
            var decision = policy.Estimate(preEstimate);
            return decision.IsAdmitted ? null : RasterAdmissionHttpResults.ToHttpResult(context, decision);
        }

        return rasterIdCount > RasterAdmissionOptions.DefaultMaxSources
            ? StandardErrorHelpers.CreatePayloadTooLarge(
                context,
                $"rasterIds may select at most {RasterAdmissionOptions.DefaultMaxSources.ToString(CultureInfo.InvariantCulture)} distinct rasters.")
            : null;
    }

    private static async Task<(RasterAdmissionDecision? AdmissionLease, IDisposable? HeavyLease, IResult? Refusal)> TryAcquireStatisticsLeasesAsync(
        HttpContext context,
        string operationName,
        List<RasterInfo> targetRasters,
        int[]? bands,
        ImageServerGeometryHelpers.GeometryEnvelope? aoiEnvelope,
        bool hasAoi,
        bool hasRendering,
        CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IRasterAdmissionPolicy>() is null &&
            targetRasters.Count > RasterAdmissionOptions.DefaultMaxSources)
        {
            return (null, null, StandardErrorHelpers.CreatePayloadTooLarge(
                context,
                $"Statistics query selected {targetRasters.Count.ToString(CultureInfo.InvariantCulture)} rasters, exceeding the limit of {RasterAdmissionOptions.DefaultMaxSources.ToString(CultureInfo.InvariantCulture)}."));
        }

        var estimate = BuildStatisticsWorkEstimate(operationName, targetRasters, bands, aoiEnvelope, hasAoi, hasRendering);
        var (admissionLease, admissionError) = RasterAdmissionHttpResults.TryAdmit(context, estimate);
        if (admissionError is not null)
        {
            return (null, null, admissionError);
        }

        var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireWithPriorLeaseAsync(context, $"imageserver.{operationName}", (admissionLease, cancellationToken))
            .ConfigureAwait(false);
        if (heavyError is not null)
        {
            return (null, null, heavyError);
        }

        return (admissionLease, heavyLease, null);
    }

    private static RasterWorkEstimate BuildStatisticsWorkEstimate(
        string operationName,
        List<RasterInfo> targetRasters,
        int[]? bands,
        ImageServerGeometryHelpers.GeometryEnvelope? aoiEnvelope,
        bool hasAoi,
        bool hasRendering)
    {
        var maxWidth = 1;
        var maxHeight = 1;
        var maxBands = 1;
        var maxBytesPerSample = 1;

        foreach (var raster in targetRasters)
        {
            var (estWidth, estHeight) = EstimateStatisticsGridDimensions(raster, aoiEnvelope, hasAoi, hasRendering);
            if (estWidth > maxWidth)
            {
                maxWidth = estWidth;
            }

            if (estHeight > maxHeight)
            {
                maxHeight = estHeight;
            }

            if (raster.BandCount > maxBands)
            {
                maxBands = raster.BandCount;
            }

            var bytesPerSample = RasterWorkEstimators.ResolveBytesPerSample(raster.PixelType);
            if (bytesPerSample > maxBytesPerSample)
            {
                maxBytesPerSample = bytesPerSample;
            }
        }

        var effectiveBands = bands is { Length: > 0 } ? bands.Length : maxBands;
        return RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
        {
            Surface = RasterSurface.ImageServer,
            Operation = operationName,
            Width = maxWidth,
            Height = maxHeight,
            Bands = effectiveBands,
            BytesPerSample = maxBytesPerSample,
            Sources = targetRasters.Count,
            IncludesDatabaseRead = true
        });
    }

    private static (int Width, int Height) EstimateStatisticsGridDimensions(
        RasterInfo raster,
        ImageServerGeometryHelpers.GeometryEnvelope? aoiEnvelope,
        bool hasAoi,
        bool hasRendering)
    {
        var nativeWidth = Math.Max(1, raster.Width);
        var nativeHeight = Math.Max(1, raster.Height);

        if (aoiEnvelope is { } aoi &&
            raster.Extent is { } ext &&
            (!aoi.Srid.HasValue || !ext.Srid.HasValue || aoi.Srid == ext.Srid))
        {
            var extWidth = ext.XMax - ext.XMin;
            var extHeight = ext.YMax - ext.YMin;
            if (double.IsFinite(extWidth) && extWidth > 0 && double.IsFinite(extHeight) && extHeight > 0)
            {
                var overlapX = Math.Max(0d, Math.Min(aoi.XMax, ext.XMax) - Math.Max(aoi.XMin, ext.XMin));
                var overlapY = Math.Max(0d, Math.Min(aoi.YMax, ext.YMax) - Math.Max(aoi.YMin, ext.YMin));
                var clippedWidth = (int)Math.Clamp(Math.Ceiling((overlapX / extWidth) * nativeWidth), 1d, nativeWidth);
                var clippedHeight = (int)Math.Clamp(Math.Ceiling((overlapY / extHeight) * nativeHeight), 1d, nativeHeight);
                return (clippedWidth, clippedHeight);
            }
        }

        if (!hasAoi && !hasRendering)
        {
            return (Math.Min(nativeWidth, 1024), Math.Min(nativeHeight, 1024));
        }

        return (nativeWidth, nativeHeight);
    }

    private static bool IsSupportedFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase);

    // Translates a GSR renderingRule into the canonical RasterIdentifyRendering threaded onto
    // the statistics/histogram store calls. Reuses the shared raster-function planner so
    // computeStatisticsHistograms honours the exact same Stretch/Colormap/Clip support matrix
    // (and 400/501 error semantics) as exportImage and identify.
    private static bool TryMapRenderingRule(
        string renderingRuleJson,
        out RasterIdentifyRendering? rendering,
        out string? error,
        out bool notImplemented)
    {
        rendering = null;
        error = null;
        notImplemented = false;

        RasterFunctionDocument document;
        try
        {
            document = System.Text.Json.JsonSerializer.Deserialize(renderingRuleJson, ImageServerJsonContext.Default.RasterFunctionDocument)
                ?? throw new System.Text.Json.JsonException("Empty renderingRule document.");
        }
        catch (System.Text.Json.JsonException)
        {
            error = "renderingRule must be a valid raster function document.";
            return false;
        }

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);
        if (!mapping.Supported)
        {
            error = mapping.Reason ?? "renderingRule is not supported on this service.";
            notImplemented = mapping.IsNotImplemented;
            return false;
        }

        // ExtractBand / BandArithmetic change the band set rather than the per-band display
        // values; the statistics store path does not yet honour them, so reject explicitly
        // rather than silently ignoring them and reporting source-band statistics.
        if (mapping.Bands is { Length: > 0 })
        {
            error = "renderingRule ExtractBand is not implemented for computeStatisticsHistograms.";
            notImplemented = true;
            return false;
        }

        if (mapping.BandArithmetic is not null)
        {
            error = "renderingRule BandArithmetic is not implemented for computeStatisticsHistograms.";
            notImplemented = true;
            return false;
        }

        if (mapping.Terrain is not null)
        {
            error = "renderingRule Terrain is not implemented for computeStatisticsHistograms.";
            notImplemented = true;
            return false;
        }

        // An Identity-only / StretchType=0 chain is an executable no-op: leave rendering null so
        // the persisted raw-source statistics contract is preserved.
        var resolved = new RasterIdentifyRendering(mapping.Stretch, mapping.Colormap, mapping.ClipRegion);
        rendering = resolved.HasRendering ? resolved : null;
        return true;
    }
}

// One statistics request: the layer, its request values, and whether an AOI geometry is required.
internal sealed class StatisticsRequest
{
    public required int LayerId { get; init; }

    public required IReadOnlyDictionary<string, StringValues> Values { get; init; }

    public StatisticsAoi Aoi { get; init; }
}

// Whether a statistics request without an AOI geometry is refused (REST computeStatisticsHistograms
// and computeHistograms, where GSR requires one) or analyses the whole layer (SOAP
// ComputeHistograms with only a mosaic or rendering rule). A COG-only layer answers either way.
internal enum StatisticsAoi
{
    Optional,
    Required,
}
