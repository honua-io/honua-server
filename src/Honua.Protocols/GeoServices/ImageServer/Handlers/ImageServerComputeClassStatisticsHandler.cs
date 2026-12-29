// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

using Honua.Core.Features.Raster.Services;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerComputeClassStatisticsHandler
{
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly RasterClassStatisticsAnalyzer _analyzer;
    private readonly ImageServerClassStatisticsOptions _options;
    private readonly ILogger<ImageServerComputeClassStatisticsHandler> _logger;

    public ImageServerComputeClassStatisticsHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        RasterClassStatisticsAnalyzer analyzer,
        IOptions<ImageServerClassStatisticsOptions> options,
        ILogger<ImageServerComputeClassStatisticsHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> ComputeAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "compute-class-statistics",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "compute-class-statistics");

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            // Class signatures describe raw source pixels; a renderingRule (stretch/colormap/band
            // math) would change the sampled values, so reject it explicitly rather than silently
            // reporting a rendered signature. A multidimensional slice selection is likewise not
            // supported by this operation.
            if (!string.IsNullOrWhiteSpace(ImageServerRequestValues.GetString(values, "renderingRule")))
            {
                ImageServerLog.InvalidClassStatisticsParameters(_logger, layerId, "renderingRule not supported");
                return StandardErrorHelpers.CreateNotImplemented(
                    context,
                    "renderingRule is not supported for computeClassStatistics; signatures are computed on source pixels.");
            }

            if (!string.IsNullOrWhiteSpace(ImageServerRequestValues.GetString(values, "multidimensionalDefinition")))
            {
                ImageServerLog.InvalidClassStatisticsParameters(_logger, layerId, "multidimensionalDefinition not supported");
                return StandardErrorHelpers.CreateNotImplemented(
                    context,
                    "multidimensionalDefinition is not supported for computeClassStatistics.");
            }

            var requestSrid = ImageServerGeometryHelpers.TryParseSrid(ImageServerRequestValues.GetString(values, "sr"));
            var parsing = new ImageServerClassDescriptions.Settings(
                requestSrid, _options.MaxClasses, GeometryServiceOverlayBudget.Create(context));
            if (!ImageServerClassDescriptions.TryParse(
                    ImageServerRequestValues.GetString(values, "classDescriptions") ?? string.Empty, parsing, out var parsedClasses, out var classesError))
            {
                ImageServerLog.InvalidClassStatisticsParameters(_logger, layerId, classesError ?? "Invalid classDescriptions");
                return StandardErrorHelpers.CreateBadRequest(context, classesError ?? "Invalid classDescriptions.");
            }

            if (!ImageServerCatalogIdParser.TryParseBandIds(ImageServerRequestValues.GetString(values, "bandIds"), out var bands, out var bandIdsError))
            {
                ImageServerLog.InvalidClassStatisticsParameters(_logger, layerId, bandIdsError ?? "Invalid bandIds");
                return StandardErrorHelpers.CreateBadRequest(context, bandIdsError ?? "Invalid bandIds.");
            }

            if (!ImageServerCatalogIdParser.TryParseRasterIds(ImageServerRequestValues.GetString(values, "rasterIds"), out var requestedRasterIds, out var rasterIdsError))
            {
                ImageServerLog.InvalidClassStatisticsParameters(_logger, layerId, rasterIdsError ?? "Invalid rasterIds");
                return StandardErrorHelpers.CreateBadRequest(context, rasterIdsError ?? "Invalid rasterIds.");
            }

            if (!ImageServerMosaicHelpers.TryParseTime(ImageServerRequestValues.GetString(values, "time"), out var timestamp, out var timeStart, out var timeError))
            {
                ImageServerLog.InvalidClassStatisticsParameters(_logger, layerId, timeError ?? "Invalid time");
                return StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time.");
            }

            var editionError = ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart);
            if (editionError != null)
            {
                return editionError;
            }

            var selection = await ResolveMosaicSelectionAsync(
                context,
                new MosaicSelectionRequest
                {
                    LayerId = layerId,
                    Resource = resolved.Resource,
                    Values = values,
                    Window = (timestamp, timeStart, requestedRasterIds),
                },
                cancellationToken).ConfigureAwait(false);
            if (selection.Error is not null)
            {
                return selection.Error;
            }

            var rasterIds = selection.RasterIds;
            var mergeStrategy = selection.MergeStrategy;

            var request = new RasterClassStatisticsRequest
            {
                LayerId = layerId,
                RasterIds = rasterIds,
                MergeStrategy = mergeStrategy,
                Bands = bands,
                MaxPixelsPerClass = _options.MaxPixelsPerClass,
                Classes = parsedClasses
                    .Select(c => new RasterClassAoi
                    {
                        ClassId = c.ClassId,
                        Name = c.Name,
                        ClipGeometry = c.ClipGeometry,
                        ClipSrid = c.ClipSrid,
                    })
                    .ToArray(),
            };

            RasterClassStatisticsResult result;
            try
            {
                result = await _analyzer.ComputeAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (RasterClassStatisticsAoiTooLargeException tooLarge)
            {
                ImageServerLog.InvalidClassStatisticsParameters(_logger, layerId, tooLarge.Message);
                return StandardErrorHelpers.CreateBadRequest(context, tooLarge.Message);
            }

            var response = new ComputeClassStatisticsResponse
            {
                ClassStatistics = result.Signatures.Select(ToEntry).ToArray(),
            };

            ImageServerLog.ClassStatisticsComputed(_logger, layerId, response.ClassStatistics.Length);
            scope.SetSuccess(response.ClassStatistics.Length);
            return Results.Json(response, ImageServerJsonContext.Default.ComputeClassStatisticsResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.ClassStatisticsFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while computing class statistics.");
        }
    }

    private readonly record struct MosaicSelectionRequest
    {
        public required int LayerId { get; init; }
        public required Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object? Resource { get; init; }
        public required IReadOnlyDictionary<string, StringValues> Values { get; init; }
        public required (DateTimeOffset? Timestamp, DateTimeOffset? TimeStart, long[]? RequestedRasterIds) Window { get; init; }
    }

    private readonly record struct MosaicSelectionResult(
        long[] RasterIds,
        RasterMergeStrategy MergeStrategy,
        IResult? Error);

    private async Task<MosaicSelectionResult> ResolveMosaicSelectionAsync(
        HttpContext context,
        MosaicSelectionRequest request,
        CancellationToken cancellationToken)
    {
        var (timestamp, timeStart, _) = request.Window;
        var rawMosaicRule = ImageServerRequestValues.GetString(request.Values, "mosaicRule");
        if (!ImageServerMosaicRule.TryParse(rawMosaicRule, out var parsedRule, out var ruleError, out var ruleNotImplemented))
        {
            ImageServerLog.InvalidClassStatisticsParameters(_logger, request.LayerId, ruleError);
            return new MosaicSelectionResult([], default, ruleNotImplemented
                ? StandardErrorHelpers.CreateNotImplemented(context, ruleError)
                : StandardErrorHelpers.CreateBadRequest(context, ruleError));
        }
        if (await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
                context, request.Resource, (timestamp, timeStart, parsedRule),
                "Class statistics query references a masked catalog field.", cancellationToken).ConfigureAwait(false) is { } maskError)
            return new MosaicSelectionResult([], default, maskError);
        if (await ValidateRequestedRasterIdsMaskAsync(context, request, cancellationToken).ConfigureAwait(false) is { } rasterIdMaskError)
            return new MosaicSelectionResult([], default, rasterIdMaskError);
        var ids = await SelectRasterIdsAsync(context, (request, parsedRule), cancellationToken).ConfigureAwait(false);
        if (ids.Error is not null)
            return new MosaicSelectionResult([], default, ids.Error);
        if (ids.RasterIds.Length == 0)
        {
            ImageServerLog.NoRastersFound(_logger, request.LayerId);
            return new MosaicSelectionResult([], default, StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer."));
        }
        if (ids.RasterIds.Length > 1 &&
            (parsedRule.Method == MosaicMethod.Unsupported ||
             parsedRule.ToOrdering() != RasterMosaicOrdering.AcquisitionNewest ||
             parsedRule.ToAttributeSort() is not null))
        {
            const string msg = "mosaicRule mosaicMethod ordering is not implemented for computeClassStatistics.";
            ImageServerLog.InvalidClassStatisticsParameters(_logger, request.LayerId, msg);
            return new MosaicSelectionResult([], default, StandardErrorHelpers.CreateNotImplemented(context, msg));
        }
        return new MosaicSelectionResult(ids.RasterIds,
            parsedRule.Operation ?? ImageServerV2Lookups.ResolveMergeStrategy(request.Resource, mosaicRule: null), null);
    }

    private static async Task<IResult?> ValidateRequestedRasterIdsMaskAsync(
        HttpContext context,
        MosaicSelectionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Window.RequestedRasterIds is not { Length: > 0 })
        {
            return null;
        }

        var maskedFields = await ImageServerCatalogSecurity.TryResolveMasksAsync(context, request.Resource, cancellationToken)
            .ConfigureAwait(false);
        return ImageServerCatalogSecurity.IsMasked(maskedFields, "OBJECTID")
            ? StandardErrorHelpers.CreateBadRequest(context, "Class statistics query references a masked catalog field.")
            : null;
    }

    private async Task<(long[] RasterIds, IResult? Error)> SelectRasterIdsAsync(
        HttpContext context,
        (MosaicSelectionRequest Request, ImageServerMosaicRule ParsedRule) input,
        CancellationToken cancellationToken)
    {
        var (request, parsedRule) = input;
        var (timestamp, timeStart, requestedRasterIds) = request.Window;
        if (requestedRasterIds is { Length: > 0 })
        {
            foreach (var id in requestedRasterIds)
            {
                if (await _rasterStore.GetRasterInfoAsync(request.LayerId, id, cancellationToken).ConfigureAwait(false) is null)
                {
                    ImageServerLog.InvalidClassStatisticsParameters(_logger, request.LayerId, $"rasterId {id} not found");
                    return ([], StandardErrorHelpers.CreateBadRequest(context, $"rasterId '{id}' not found in layer."));
                }
            }

            return (parsedRule.RestrictedRasterIds is { } lockedIds
                ? requestedRasterIds.Intersect(lockedIds).ToArray()
                : requestedRasterIds, null);
        }

        var isLockRaster = parsedRule.Method == MosaicMethod.LockRaster;
        var selected = await _rasterStore.QueryRastersAsync(
            request.LayerId,
            new RasterSelectionQuery
            {
                Timestamp = isLockRaster ? null : timestamp,
                TimeStart = isLockRaster ? null : timeStart,
            },
            cancellationToken).ConfigureAwait(false);
        return (parsedRule.RestrictToLockedRasters(selected).Select(r => r.Id).ToArray(), null);
    }

    private static ClassStatisticEntry ToEntry(RasterClassSignature signature)
    {
        var bandCount = signature.Bands.Length;
        var min = new double[bandCount];
        var max = new double[bandCount];
        var stdDev = new double[bandCount];
        for (var i = 0; i < bandCount; i++)
        {
            min[i] = signature.BandSummaries[i].Min;
            max[i] = signature.BandSummaries[i].Max;
            stdDev[i] = signature.BandSummaries[i].StandardDeviation;
        }

        return new ClassStatisticEntry
        {
            ClassId = signature.ClassId,
            Name = signature.Name,
            Count = signature.PixelCount,
            Bands = signature.Bands,
            Mean = signature.Mean,
            Min = min,
            Max = max,
            StandardDeviation = stdDev,
            CovarianceMatrix = signature.Covariance,
        };
    }

}
