// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Linq;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerRasterMetadataHandler
{
    private const int DefaultBinCount = 256;

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly ILogger<ImageServerRasterMetadataHandler> _logger;

    public ImageServerRasterMetadataHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        ILogger<ImageServerRasterMetadataHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IResult> GetStatisticsAsync(HttpContext context, int layerId, CancellationToken cancellationToken)
        => ExecuteAsync(new MetadataOperationRequest(context, layerId, "statistics"), async (snapshot, resolved) =>
        {
            var rasters = await _rasterStore.ListRastersAsync(layerId, cancellationToken);
            if (rasters.Length == 0)
            {
                return await TryAnswerStatisticsFromCogsAsync(context, (layerId, snapshot, resolved), cancellationToken).ConfigureAwait(false);
            }

            var rasterIds = rasters.Select(r => r.Id).ToArray();
            var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null);
            var scope = ImageServerStatisticsBudget.CaptureScope(context);
            var operationKey = ImageServerStatisticsBudget.CreateStatisticsOperationKey(new()
            {
                SchemaName = scope.SchemaName, LayerId = layerId, RasterIds = rasterIds, MergeStrategy = mergeStrategy, TenantId = scope.TenantId,
            });
            var statistics = await ImageServerStatisticsBudget.ResolveAsync(
                new ImageServerStatisticsBudget.StatisticsBackfillRequest<RasterStatistics>
                {
                    ScopeFactory = context.RequestServices.GetRequiredService<IServiceScopeFactory>(),
                    OperationKey = operationKey,
                    Scope = scope,
                    Operation = (services, ct) =>
                    {
                        var rasterStore = services.GetRequiredService<IRasterStore>();
                        return rasterIds.Length == 1
                            ? rasterStore.GetStatisticsAsync(layerId, rasterIds[0], bands: null, cancellationToken: ct)
                            : rasterStore.GetMosaicStatisticsAsync(layerId, rasterIds, mergeStrategy, bands: null, cancellationToken: ct);
                    },
                    OnBudgetExceeded = ImageServerStatisticsBudget.MarkResponseIncomplete(context.Response, _logger, layerId),
                    Budget = ImageServerStatisticsBudget.Timeout,
                },
                cancellationToken);
            return BuildStatisticsOutcome(layerId, statistics);
        }, cancellationToken);

    private async Task<MetadataOperationResult> TryAnswerStatisticsFromCogsAsync(
        HttpContext context,
        (int LayerId, MetadataV2GraphSnapshot Snapshot, ImageServerV2Lookups.ResolvedImageLayer Resolved) target,
        CancellationToken cancellationToken)
    {
        var cogs = await ImageServerCogStatistics.TryComputeAsync(
            context,
            new ImageServerCogStatisticsRequest(new(target.Snapshot, target.Resolved.Publication, []), Bands: null, DefaultBinCount),
            cancellationToken).ConfigureAwait(false);
        if (cogs is null)
        {
            return MetadataOperationResult.Success(Results.Json(new StatisticsResourceResponse { Statistics = [] }, ImageServerJsonContext.Default.StatisticsResourceResponse), 0);
        }

        return cogs.Refusal is { } refusal
            ? MetadataOperationResult.Failure(refusal)
            : BuildStatisticsOutcome(target.LayerId, cogs.Statistics);
    }

    private MetadataOperationResult BuildStatisticsOutcome(int layerId, RasterStatistics[] statistics)
    {
        var entries = ProjectStatisticsEntries(statistics);
        ImageServerLog.StatisticsHistogramsComputed(_logger, layerId, entries.Length);
        return MetadataOperationResult.Success(Results.Json(new StatisticsResourceResponse { Statistics = entries }, ImageServerJsonContext.Default.StatisticsResourceResponse), entries.Length);
    }

    private static StatisticsEntry[] ProjectStatisticsEntries(RasterStatistics[] statistics)
        => Array.ConvertAll(statistics, static s => new StatisticsEntry
        {
            Min = s.MinValue is { } min && double.IsFinite(min) ? min : 0,
            Max = s.MaxValue is { } max && double.IsFinite(max) ? max : 0,
            Mean = s.MeanValue is { } mean && double.IsFinite(mean) ? mean : 0,
            StandardDeviation = s.StandardDeviation is { } std && double.IsFinite(std) ? std : 0,
            Count = s.ValidPixelCount,
        });

    public Task<IResult> GetHistogramsAsync(HttpContext context, int layerId, CancellationToken cancellationToken)
        => ExecuteAsync(new MetadataOperationRequest(context, layerId, "histograms"), async (_, resolved) =>
        {
            var rasters = await _rasterStore.ListRastersAsync(layerId, cancellationToken);
            if (rasters.Length == 0)
            {
                ImageServerLog.NoRastersFound(_logger, layerId);
                return MetadataOperationResult.Failure(StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer."));
            }

            var (entries, budgetExceeded) = await ReadHistogramsCoreAsync(
                layerId, (rasters, ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null), null), cancellationToken).ConfigureAwait(false);
            if (budgetExceeded)
            {
                return MetadataOperationResult.Failure(StandardErrorHelpers.CreateServiceUnavailable(context, "Histograms computation exceeded the synchronous time budget.", retryable: true));
            }

            ImageServerLog.StatisticsHistogramsComputed(_logger, layerId, entries.Length);
            return MetadataOperationResult.Success(Results.Json(new HistogramsResourceResponse { Histograms = entries }, ImageServerJsonContext.Default.HistogramsResourceResponse), entries.Length);
        }, cancellationToken);

    internal async Task<BandHistogram[]> ReadHistogramsAsync(
        int layerId,
        IReadOnlyList<RasterInfo> rasters,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken,
        int[]? bands = null)
        => (await ReadHistogramsCoreAsync(layerId, (rasters, mergeStrategy, bands), cancellationToken).ConfigureAwait(false)).Entries;

    private async Task<(BandHistogram[] Entries, bool BudgetExceeded)> ReadHistogramsCoreAsync(
        int layerId,
        (IReadOnlyList<RasterInfo> Rasters, RasterMergeStrategy MergeStrategy, int[]? Bands) input,
        CancellationToken cancellationToken)
    {
        var budgetExceeded = false;
        var histograms = await ImageServerStatisticsBudget.ResolveCancellableAsync(
            ct => input.Rasters.Count == 1
                ? _rasterStore.GetHistogramsAsync(layerId, input.Rasters[0].Id, input.Bands, DefaultBinCount, cancellationToken: ct)
                : _rasterStore.GetMosaicHistogramsAsync(layerId, input.Rasters.Select(r => r.Id).ToArray(), input.MergeStrategy, input.Bands, DefaultBinCount, cancellationToken: ct),
            onBudgetExceeded: () =>
            {
                budgetExceeded = true;
                ImageServerLog.StatisticsComputeBudgetExceeded(_logger, layerId, ImageServerStatisticsBudget.Timeout.TotalSeconds);
            },
            cancellationToken);

        var ordered = histograms.Where(h => input.Bands is null || input.Bands.Contains(h.Band)).OrderBy(static h => h.Band).ToArray();
        return (Array.ConvertAll(ordered, ImageServerHistogramProjection.Project), budgetExceeded);
    }

    public Task<IResult> GetRasterFunctionInfosAsync(HttpContext context, int layerId, CancellationToken cancellationToken)
        => ExecuteAsync(new MetadataOperationRequest(context, layerId, "raster-function-infos"), (_, _) =>
        {
            // "None" is the GSR-conventional identity entry advertised by every image
            // service; the remaining names are the functions the planner walks. Advertising
            // exactly the planner's supported set keeps the resource honest — clients see
            // only functions the service can actually validate/plan.
            var entries = new[]
            {
                new RasterFunctionInfoEntry
                {
                    Name = "None",
                    Description = "No raster function is applied; pixels are returned as stored.",
                    Help = string.Empty,
                },
                new RasterFunctionInfoEntry
                {
                    Name = "Identity",
                    Description = "Passes the source raster through unchanged.",
                    Help = string.Empty,
                },
                new RasterFunctionInfoEntry
                {
                    Name = "Stretch",
                    Description = "Applies a stretch (esriRasterStretchType) to enhance contrast.",
                    Help = string.Empty,
                },
                new RasterFunctionInfoEntry
                {
                    Name = "Colormap",
                    Description = "Maps single-band pixel values to RGBA using explicit [value, r, g, b] stops, a named ColorrampName, or an inline algorithmic/multipart Colorramp object.",
                    Help = string.Empty,
                },
                new RasterFunctionInfoEntry
                {
                    Name = "Clip",
                    Description = "Clips the raster to a clipping geometry or extent.",
                    Help = string.Empty,
                },
                new RasterFunctionInfoEntry
                {
                    Name = "ExtractBand",
                    Description = "Selects and reorders output bands by 0-based band index (BandIds).",
                    Help = string.Empty,
                },
                new RasterFunctionInfoEntry
                {
                    Name = "BandArithmetic",
                    Description = "Derives an analytic band from two source bands: Method 1 (NDVI), 2 (SAVI) or 18 (NDWI), with 1-based BandIndexes such as \"4 3\".",
                    Help = string.Empty,
                },
            };

            var result = Results.Json(
                new RasterFunctionInfosResponse { RasterFunctionInfos = entries },
                ImageServerJsonContext.Default.RasterFunctionInfosResponse);
            return Task.FromResult(MetadataOperationResult.Success(result, entries.Length));
        }, cancellationToken);

    public Task<IResult> GetRasterAttributeTableAsync(HttpContext context, int layerId, CancellationToken cancellationToken)
        => ExecuteAsync(new MetadataOperationRequest(context, layerId, "raster-attribute-table"), async (_, _) =>
        {
            var primary = await _rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken);
            if (primary is null)
            {
                ImageServerLog.NoRastersFound(_logger, layerId);
                return MetadataOperationResult.Failure(StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer."));
            }

            var response = new RasterAttributeTableResponse
            {
                ObjectIdFieldName = "OBJECTID",
                Fields =
                [
                    new RasterAttributeTableField { Name = "OBJECTID", Type = "esriFieldTypeOID", Alias = "OBJECTID" },
                    new RasterAttributeTableField { Name = "Value", Type = "esriFieldTypeInteger", Alias = "Value" },
                    new RasterAttributeTableField { Name = "Count", Type = "esriFieldTypeInteger", Alias = "Count" },
                ],
                Features = [],
            };

            return MetadataOperationResult.Success(Results.Json(response, ImageServerJsonContext.Default.RasterAttributeTableResponse), 0);
        }, cancellationToken);

    public Task<IResult> GetColormapAsync(
        HttpContext context,
        int layerId,
        string? renderingRule,
        CancellationToken cancellationToken)
        => ExecuteAsync(new MetadataOperationRequest(context, layerId, "colormap"), (_, _) =>
        {
            if (!TryResolveRendererColormap(renderingRule, out var colormap, out var invalidReason))
            {
                if (invalidReason is not null)
                {
                    ImageServerLog.RasterMetadataResourceFailed(
                        _logger, new InvalidOperationException(invalidReason), layerId, "colormap");
                    return Task.FromResult(MetadataOperationResult.Failure(
                        StandardErrorHelpers.CreateBadRequest(context, invalidReason)));
                }

                // No renderer colormap available. A continuous raster has no intrinsic colormap, so
                // return the GSR "not available" response rather than fabricating one.
                return Task.FromResult(MetadataOperationResult.Failure(
                    StandardErrorHelpers.CreateBadRequest(
                        context,
                        "Colormap is not available for this image service. Supply a renderingRule whose Colormap " +
                        "function (explicit [value, r, g, b] stops, a ColorrampName, or an inline Colorramp object) " +
                        "resolves a colormap.")));
            }

            var stops = BuildColormapStops(colormap);
            ImageServerLog.StatisticsHistogramsComputed(_logger, layerId, stops.Length);
            return Task.FromResult(MetadataOperationResult.Success(
                Results.Json(
                    new ColormapResourceResponse { Colormap = stops },
                    ImageServerJsonContext.Default.ColormapResourceResponse),
                stops.Length));
        }, cancellationToken);

    // Resolves the renderer colormap from a supplied renderingRule using the shared planner.
    // Returns false with a non-null invalidReason when the renderingRule is malformed/unsupported,
    // and false with a null invalidReason when no colormap is available (the not-available case).
    private static bool TryResolveRendererColormap(
        string? renderingRule,
        out RasterColormap colormap,
        out string? invalidReason)
    {
        colormap = null!;
        invalidReason = null;

        if (string.IsNullOrWhiteSpace(renderingRule))
        {
            return false;
        }

        RasterFunctionDocument? document;
        try
        {
            document = JsonSerializer.Deserialize(
                renderingRule, ImageServerJsonContext.Default.RasterFunctionDocument);
        }
        catch (JsonException)
        {
            invalidReason = "renderingRule must be a valid raster function document.";
            return false;
        }

        if (document is null)
        {
            invalidReason = "renderingRule must be a valid raster function document.";
            return false;
        }

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);
        if (!mapping.Supported)
        {
            invalidReason = mapping.Reason ?? "renderingRule is not supported on this service.";
            return false;
        }

        if (mapping.Colormap is { Entries.Count: > 0 } resolved)
        {
            colormap = resolved;
            return true;
        }

        // Supported renderingRule that carries no Colormap function -> colormap not available.
        return false;
    }

    private static int[][] BuildColormapStops(RasterColormap colormap)
        => colormap.Entries
            .OrderBy(static e => e.Value)
            .Select(static e => new[]
            {
                (int)Math.Round(e.Value, MidpointRounding.AwayFromZero),
                e.Red,
                e.Green,
                e.Blue,
            })
            .ToArray();

    private sealed record MetadataOperationRequest(HttpContext Context, int LayerId, string OperationName);

    private readonly record struct MetadataOperationResult(IResult Result, int? SuccessCount)
    {
        public static MetadataOperationResult Success(IResult result, int count) => new(result, count);
        public static MetadataOperationResult Failure(IResult result) => new(result, null);
    }

    private async Task<IResult> ExecuteAsync(
        MetadataOperationRequest request,
        Func<MetadataV2GraphSnapshot, ImageServerV2Lookups.ResolvedImageLayer, Task<MetadataOperationResult>> body,
        CancellationToken cancellationToken)
    {
        var (context, layerId, operationName) = request;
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

            var outcome = await body(snapshot, resolved).ConfigureAwait(false);
            if (outcome.SuccessCount is { } count)
            {
                scope.SetSuccess(count);
            }

            return outcome.Result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.RasterMetadataResourceFailed(_logger, ex, layerId, operationName);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the raster metadata resource.");
        }
    }
}
