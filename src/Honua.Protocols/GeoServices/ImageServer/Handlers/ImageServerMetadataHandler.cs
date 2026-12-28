// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Internal;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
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
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerMetadataHandler
{
    // A minimum pixel size of zero matches the reference GSR server and means no zoom-in limit; a positive value is in raster units and hides a geographic layer at ordinary map scales.
    private const double MinPixelSize = 0;

    // A maximum pixel size of zero matches the reference GSR server and means no zoom-out limit.
    private const double MaxPixelSize = 0;

    private const int MaxImageHeight = 4096;

    private const int MaxImageWidth = 4096;

    private const int MaxRecordCount = 1000;

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly IImageServerMultidimensionalInfoBuilder _multidimensionalInfoBuilder;
    private readonly ILogger<ImageServerMetadataHandler> _logger;

    public ImageServerMetadataHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        IImageServerMultidimensionalInfoBuilder multidimensionalInfoBuilder,
        ILogger<ImageServerMetadataHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _multidimensionalInfoBuilder = multidimensionalInfoBuilder ?? throw new ArgumentNullException(nameof(multidimensionalInfoBuilder));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private readonly record struct ServiceStatisticsInput()
    {
        public required int LayerId { get; init; }
        public required RasterInfo[] Rasters { get; init; }
        public required RasterInfo ReferenceRaster { get; init; }
        public required long[] RasterIds { get; init; }
        public required RasterMergeStrategy MergeStrategy { get; init; }
    }

    private Task<RasterStatistics[]> ResolveServiceStatisticsAsync(
        HttpContext context,
        ServiceStatisticsInput input,
        CancellationToken cancellationToken)
    {
        var statisticsScope = ImageServerStatisticsBudget.CaptureScope(context);
        return ImageServerStatisticsBudget.ResolveAsync(
            new ImageServerStatisticsBudget.StatisticsBackfillRequest<RasterStatistics>
            {
                ScopeFactory = context.RequestServices.GetRequiredService<IServiceScopeFactory>(),
                OperationKey = ImageServerStatisticsBudget.CreateStatisticsOperationKey(
                    new ImageServerStatisticsBudget.StatisticsOperationKey
                    {
                        SchemaName = statisticsScope.SchemaName,
                        LayerId = input.LayerId,
                        RasterIds = input.RasterIds,
                        MergeStrategy = input.MergeStrategy,
                        TenantId = statisticsScope.TenantId,
                    }),
                Scope = statisticsScope,
                Operation = (services, ct) =>
                {
                    var rasterStore = services.GetRequiredService<IRasterStore>();
                    return input.Rasters.Length == 1
                        ? rasterStore.GetStatisticsAsync(input.LayerId, input.ReferenceRaster.Id, cancellationToken: ct)
                        : rasterStore.GetMosaicStatisticsAsync(
                            input.LayerId, input.RasterIds, input.MergeStrategy, cancellationToken: ct);
                },
                OnBudgetExceeded = ImageServerStatisticsBudget.MarkResponseIncomplete(context.Response, _logger, input.LayerId),
                Budget = ImageServerStatisticsBudget.Timeout,
            },
            cancellationToken);
    }

    public async Task<IResult> GetServiceInfoAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken = default)
    {
        // Intentionally not a `using` declaration: featureActivity must stay live and
        // undisposed through the catch block below so RecordException can still attach the
        // exception to the in-flight activity. Disposing via a using-scope ending inside the
        // try would stop the activity before the catch runs, dropping exception telemetry.
        Activity? featureActivity = null;

        try
        {
            // Get layer definition from the Metadata v2 graph
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            // Start telemetry activity
            featureActivity = HonuaTelemetry.StartFeatureActivity(
                "metadata",
                HonuaTelemetry.Protocols.ImageServer,
                layerId.ToString(CultureInfo.InvariantCulture));
            featureActivity?.SetTag(HonuaTelemetry.Tags.Operation, "get-service-info");

            // Get raster information
            var rasters = await _rasterStore.ListRastersAsync(layerId, cancellationToken);
            var cogs = await ImageServerCogRasters.ResolveAsync(
                context, new(snapshot, resolved.Publication, rasters), cancellationToken).ConfigureAwait(false);
            if (cogs.Refusal is { } refusal)
            {
                return refusal;
            }

            rasters = cogs.Rasters;

            if (rasters.Length == 0)
            {
                ImageServerLog.NoRastersFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer.");
            }

            var aggregateExtent = ImageServerMosaicHelpers.ComputeAggregateExtent(rasters);
            var referenceRaster = rasters[0];
            var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null);

            // Discover multidimensional coverage metadata (cubes) registered for the
            // layer so the service advertises hasMultidimensions and inline info that
            // matches the dedicated /multidimensionalInfo operation.
            var multidimensionalInfo = await _multidimensionalInfoBuilder
                .BuildAsync(layerId, cancellationToken)
                .ConfigureAwait(false);

            // Get raster statistics for the layer mosaic. Bounded: a cold-cache backfill
            // over a large mosaic (many rasters, high resolution) can take far longer
            // than this request's own host-level deadline, which would otherwise hang
            // the whole metadata response instead of just omitting statistics.
            var rasterIds = rasters.Select(r => r.Id).ToArray();
            RasterStatistics[] statistics = cogs.FromCogs
                ? []
                : await ResolveServiceStatisticsAsync(
                    context,
                    new ServiceStatisticsInput
                    {
                        LayerId = layerId,
                        Rasters = rasters,
                        ReferenceRaster = referenceRaster,
                        RasterIds = rasterIds,
                        MergeStrategy = mergeStrategy,
                    },
                    cancellationToken);

            // A registered multidimensional coverage is the raster the slices come from.
            // Describe that grid instead of a co-registered base raster.
            var coverageGrid = await _multidimensionalInfoBuilder
                .DescribeGridAsync(layerId, cancellationToken)
                .ConfigureAwait(false);
            if (coverageGrid is not null)
            {
                referenceRaster = ImageServerCoverageRaster.Apply(referenceRaster, coverageGrid);
                statistics = ImageServerCoverageRaster.Statistics(coverageGrid);
            }

            // Get raster extent
            var extent = coverageGrid?.Extent ?? aggregateExtent;
            if (extent == null)
            {
                ImageServerLog.ExtentNotAvailable(_logger, layerId);
                return StandardErrorHelpers.CreateInternalServerError(context, "Unable to determine raster extent.");
            }

            // Tiled-consumption advertising is opt-in and defaults OFF. The same
            // service descriptor is returned from the conf.json route the GSR
            // Maps SDK for .NET native runtime reads while loading an
            // ImageServiceRaster; advertising a cache (singleFusedMapCache:true /
            // tileInfo) makes that native parser treat the dynamic service as cached
            // and reject the exportImage config. Enabling the flag emits the
            // static WebMercatorQuad tileInfo that L.esri.tiledMapLayer requires while
            // leaving the default dynamic contract untouched.
            var tileMetadataOptions = context.RequestServices
                .GetRequiredService<IOptions<ImageServerTileMetadataOptions>>().Value;
            var advertiseTileCache = tileMetadataOptions.Enabled;
            var tileInfo = advertiseTileCache
                ? ImageServerTileInfoBuilder.Build(tileMetadataOptions.MaxLevel)
                : null;

            var maskedFields = await ImageServerCatalogSecurity.TryResolveMasksAsync(context, resolved.Resource, cancellationToken)
                .ConfigureAwait(false);

            // Build service info response
            var serviceInfo = new ImageServerServiceInfo
            {
                ServiceDescription = resolved.Description ?? $"Image service for {resolved.DisplayName}",
                Name = resolved.DisplayName,
                Description = resolved.Description,
                // Emit the standard raster-catalog attribute fields so GSR clients
                // (notably the GSR client SDKs, which calls
                // fields.find(...) during ImageryLayer.load) get a non-null fields
                // array with the OID field they expect.
                Fields = ImageServerCatalogFields.Schema(maskedFields),
                ObjectIdField = "OBJECTID",
                Extent = BuildExtent(extent.Value),
                // The native .NET ImageServiceRaster.LoadAsync reads fullExtent /
                // initialExtent (not the legacy `extent`) and the storageInfo block;
                // without them it fails "Failed to read configuration data".
                FullExtent = BuildExtent(extent.Value),
                InitialExtent = BuildExtent(extent.Value),
                // A real dynamic (non-fused-cache) GSR ImageServer omits storageInfo
                // entirely (verified against a public GSR ImageServer). Emitting it
                // makes the GSR client SDKs native runtime treat the service
                // as cached and reject the config; honua serves dynamic imagery via
                // exportImage, so omit storageInfo and the root block size.
                StorageInfo = null,
                BlockWidth = null,
                BlockHeight = null,
                SpatialReference = CreateSpatialReference(extent.Value.Srid ?? referenceRaster.Srid),
                // A coverage grid replaces the base mosaic. Its geotransform is the
                // cell size; the base rasters' transforms would keep advertising the
                // co-registered raster.
                PixelSizeX = CalculatePixelSize(coverageGrid is null ? rasters : [referenceRaster], extent.Value),
                PixelSizeY = CalculatePixelSize(coverageGrid is null ? rasters : [referenceRaster], extent.Value, isHeight: true),
                BandCount = referenceRaster.BandCount,
                PixelType = MapPixelType(referenceRaster.PixelType),
                MinPixelSize = MinPixelSize,
                MaxPixelSize = MaxPixelSize,
                // Desktop GSR clients will not draw outside these. Zero is the GSR "no limit" sentinel
                // (SOAP GetServiceInfo already advertises it). Omitting the scales, or publishing
                // a positive minPixelSize, leaves the layer in the contents pane with a legend
                // and no pixels.
                MinScale = 0,
                MaxScale = 0,
                CopyrightText = CopyrightFor(snapshot, resolved),
                ServiceDataType = "esriImageServiceDataTypeGeneric",
                MinValues = statistics.Select(s => s.MinValue ?? 0).ToArray(),
                MaxValues = statistics.Select(s => s.MaxValue ?? 0).ToArray(),
                MeanValues = statistics.Select(s => s.MeanValue ?? 0).ToArray(),
                StdvValues = statistics.Select(s => s.StandardDeviation ?? 0).ToArray(),
                Capabilities = cogs.FromCogs ? ImageServerCogRasters.Capabilities : "Catalog,Image,Metadata,Mensuration,Pixels,Statistics",
                MensurationCapabilities = "Basic",
                MaxImageHeight = MaxImageHeight,
                MaxImageWidth = MaxImageWidth,
                MaxRecordCount = MaxRecordCount,
                SingleFusedMapCache = advertiseTileCache,
                CacheType = null,
                TileInfo = tileInfo,
                HasHistograms = !cogs.FromCogs,
                // Capability fields describe what the request pipeline executes: raster
                // functions run through renderingRule, the mosaic methods are exactly those the
                // mosaic-rule parser executes, and a rule-less request composites newest
                // acquisition first under the resource merge strategy.
                AllowRasterFunction = true,
                AllowedMosaicMethods = ImageServerMosaicRule.AllowedMosaicMethods,
                DefaultMosaicMethod = ImageServerMosaicRule.DefaultMosaicMethod,
                SortField = ImageServerMosaicRule.DefaultSortField,
                MosaicOperator = MapMosaicOperator(mergeStrategy),
                TimeInfo = BuildTimeInfo(ImageServerV2Lookups.ReadTimeFieldHints(resolved.Resource), rasters, maskedFields),
                HasMultidimensions = multidimensionalInfo is { Variables.Length: > 0 },
                MultidimensionalInfo = multidimensionalInfo is { Variables.Length: > 0 } ? multidimensionalInfo : null
            };

            ImageServerLog.ServiceInfoGenerated(_logger, layerId, referenceRaster.BandCount, statistics.Length);

            // Record telemetry success
            HonuaTelemetry.SetSuccess(featureActivity, 1);

            return Results.Json(serviceInfo, ImageServerJsonContext.Default.ImageServerServiceInfo);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.ServiceInfoFailed(_logger, ex, layerId);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while retrieving service information.");
        }
        finally
        {
            DeferredDisposal.Dispose(featureActivity);
        }
    }

    // Credits follow the crosswalk like FeatureServer and MapServer: attribution, else the inherited licence.
    private static string CopyrightFor(MetadataV2GraphSnapshot snapshot, ImageServerV2Lookups.ResolvedImageLayer resolved)
    {
        if (resolved.Resource is null)
        {
            return string.Empty;
        }

        var service = snapshot.Index.ServicesById.GetValueOrDefault(resolved.Publication.ServiceId);
        var governance = DescriptiveMetadataResolver.GovernanceFor(snapshot.Graph, resolved.Resource, service);
        return (string.IsNullOrWhiteSpace(governance.Attribution) ? governance.License : governance.Attribution) ?? string.Empty;
    }

    private static SpatialReference CreateSpatialReference(int? srid)
    {
        return new SpatialReference
        {
            Wkid = srid ?? 4326, // Default to WGS84
            LatestWkid = srid ?? 4326
        };
    }

    private static ImageServerExtent BuildExtent(RasterExtent extent) => new()
    {
        XMin = extent.XMin,
        YMin = extent.YMin,
        XMax = extent.XMax,
        YMax = extent.YMax,
        SpatialReference = CreateSpatialReference(extent.Srid)
    };

    private static double CalculatePixelSize(RasterInfo[] rasters, RasterExtent extent, bool isHeight = false)
    {
        var transformIndex = isHeight ? 5 : 1;
        var nativePixelSize = rasters
            .Select(r => r.GeoTransform is { } transform && transform.Length > transformIndex
                ? Math.Abs(transform[transformIndex])
                : 0d)
            .Where(value => double.IsFinite(value) && value > 0)
            .DefaultIfEmpty(0d)
            .Min();
        if (nativePixelSize > 0)
        {
            // Service resolution is the finest source resolution, independent of
            // mosaic alignment and floating-point rounding of aggregate bounds.
            return nativePixelSize;
        }

        var pixelCount = isHeight ? rasters[0].Height : rasters[0].Width;
        if (pixelCount <= 0)
            return 0;

        return isHeight
            ? (extent.YMax - extent.YMin) / pixelCount
            : (extent.XMax - extent.XMin) / pixelCount;
    }

    // GSR mosaicOperator for the merge strategy that resolves contested pixels. The default
    // ordering is newest acquisition first, so Newest keeps the first raster and Oldest the last.
    private static string MapMosaicOperator(RasterMergeStrategy mergeStrategy) => mergeStrategy switch
    {
        RasterMergeStrategy.Oldest => "Last",
        RasterMergeStrategy.Average => "Mean",
        RasterMergeStrategy.Max => "Max",
        RasterMergeStrategy.Min => "Min",
        _ => "First"
    };

    private static string MapPixelType(string postgisPixelType)
    {
        // Map PostGIS pixel types to GSR pixel types
        return postgisPixelType.ToUpperInvariant() switch
        {
            "8BUI" => "U8",
            "8BSI" => "S8",
            "16BUI" => "U16",
            "16BSI" => "S16",
            "32BUI" => "U32",
            "32BSI" => "S32",
            "32BF" => "F32",
            "64BF" => "F64",
            _ => "U8" // Default fallback
        };
    }

    private static ImageServerTimeInfo? BuildTimeInfo(
        (string? StartTimeField, string? EndTimeField, string? TrackIdField) timeHints,
        IReadOnlyList<RasterInfo> rasters,
        ImmutableArray<string> maskedFields)
    {
        if (ImageServerCatalogTime.Resolve(timeHints, rasters, maskedFields) is not { } time)
        {
            return null;
        }

        return new ImageServerTimeInfo
        {
            StartTimeField = time.StartTimeField,
            EndTimeField = time.EndTimeField,
            TrackIdField = time.TrackIdField,
            TimeExtent = time.TimeExtent,
            TimeReference = new ImageServerTimeReference()
        };
    }

}
