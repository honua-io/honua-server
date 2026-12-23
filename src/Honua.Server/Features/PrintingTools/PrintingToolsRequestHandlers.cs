// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Authentication;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Rendering;
using Honua.ServiceDefaults;
using Honua.Server.Features.PrintingTools.Layout;
using Honua.Server.Features.PrintingTools.Models;
using PrintLayoutTemplate = Honua.Server.Features.PrintingTools.Models.PrintLayoutTemplate;
using SkiaSharp;

namespace Honua.Server.Features.PrintingTools;

internal static partial class PrintingToolsRequestHandlers
{
    private const int DefaultDpi = 96;
    private const int MaxDpi = 600;
    // Max pixel dimension per axis.  At MaxDpi (600) with the largest layout
    // template (A3 Landscape) page dimensions resolve to ~9 921 × 7 016 px
    // (~278 MB RGBA surface).  Layout templates are Pro-edition-gated and
    // server-defined, so the memory ceiling is bounded by design.
    private const int MaxOutputDimension = 4096;
    private const int MaxFeaturesPerLayer = 10_000;
    private static readonly RasterRenderCapacityLimiter FallbackRenderLimiter = new();

    internal static readonly TimeSpan ResultTtl = TimeSpan.FromHours(24);

    internal static async Task<PrintExecution?> ExecuteAsync(
        WebMapDefinition webMap,
        string format,
        string templateName,
        int dpi,
        IResourceValidator resourceValidator,
        IMetadataV2GraphProvider metadataGraphProvider,
        IFeatureReader featureReader,
        ILayerStyleCatalog styleCatalog,
        ILogger logger,
        CancellationToken cancellationToken,
        ClaimsPrincipal? callerPrincipal = null,
        ICrsRegistry? crsRegistry = null,
        IServiceProvider? authorizationServices = null,
        string? tenantId = null)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("print.execute", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, "PrintingTools");
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "execute");
        activity?.SetTag("print.template", templateName);
        activity?.SetTag("print.format", format);
        activity?.SetTag("print.dpi", dpi);
        var stopwatch = Stopwatch.StartNew();

        // Validate and resolve template
        if (!LayoutTemplateRegistry.TryGetTemplate(templateName, out var template))
        {
            return null;
        }

        // Edition gating is enforced by the endpoint layer (ValidateAndResolveRequestAsync)
        // before this method is called. No redundant check here.

        try
        {
            // Resolve visible layers once — shared by both map-frame rendering and legend
            // building to avoid duplicate service validation and style catalog calls.
            var resolvedLayers = await MaterializeVisibleLayersAsync(
                webMap,
                resourceValidator,
                metadataGraphProvider,
                styleCatalog,
                callerPrincipal,
                authorizationServices,
                tenantId,
                cancellationToken);

            // Render map frame
            var mapFrameBytes = await RenderMapFrameAsync(
                webMap, template, dpi, resolvedLayers, featureReader, logger, cancellationToken, crsRegistry, authorizationServices, tenantId);

            if (mapFrameBytes is null)
            {
                return null;
            }

            // Build legend swatches for layout templates (honor showLegend option)
            List<LegendSwatchEntry>? legendEntries = null;
            if (!template.IsMapOnly && template.Legend is not null
                && webMap.LayoutOptions?.ShowLegend != false)
            {
                legendEntries = await BuildLegendEntriesAsync(resolvedLayers, authorizationServices, cancellationToken).ConfigureAwait(false);
            }

            // Get layout options
            var titleText = webMap.LayoutOptions?.TitleText;
            var attributionText = webMap.LayoutOptions?.CopyrightText ?? "Powered by Honua";

            // Calculate scale denominator from extent (only needed for layout templates with a scale bar)
            var scaleDenominator = template.IsMapOnly
                ? 0.0
                : await CalculateScaleDenominatorAsync(webMap, template, dpi, crsRegistry, cancellationToken).ConfigureAwait(false);

            // Compose the layout — full-page dimensions for layout templates, map-frame for MAP_ONLY
            var (pageWidthPx, pageHeightPx) = template.IsMapOnly
                ? ResolveOutputDimensions(webMap, template, dpi)
                : ((int)(template.PageWidth * dpi / 72f), (int)(template.PageHeight * dpi / 72f));

            // When MAP_ONLY with custom outputSize, construct a runtime template whose
            // page/map-frame dimensions match the resolved pixels (in points) so the
            // LayoutComposer draws into the correct rect instead of the fixed Letter slot.
            var compositionTemplate = template;
            if (template.IsMapOnly)
            {
                var pagePtW = pageWidthPx * 72f / dpi;
                var pagePtH = pageHeightPx * 72f / dpi;
                compositionTemplate = new PrintLayoutTemplate
                {
                    Name = template.Name,
                    Label = template.Label,
                    PageWidth = pagePtW,
                    PageHeight = pagePtH,
                    MapFrame = new LayoutSlot { X = 0, Y = 0, Width = pagePtW, Height = pagePtH }
                };
            }

            byte[] outputBytes;
            string contentType;
            string fileName;

            if (format.Equals(PrintOutputFormat.Pdf, StringComparison.OrdinalIgnoreCase))
            {
                outputBytes = RenderPdf(compositionTemplate, pageWidthPx, pageHeightPx, mapFrameBytes, legendEntries, titleText, attributionText, scaleDenominator, dpi);
                contentType = PrintOutputFormat.GetContentType(format);
                fileName = $"print_output{PrintOutputFormat.GetExtension(format)}";
            }
            else
            {
                await using var pageLease = await AcquireRenderLeaseAsync(
                    authorizationServices, (pageWidthPx, pageHeightPx), cancellationToken).ConfigureAwait(false);
                using var surface = CreateSurface(pageWidthPx, pageHeightPx);
                LayoutComposer.Compose(surface.Canvas, compositionTemplate, mapFrameBytes, legendEntries, titleText, attributionText, scaleDenominator, dpi);
                outputBytes = EncodeRaster(surface, format);
                contentType = PrintOutputFormat.GetContentType(format);
                fileName = $"print_output{PrintOutputFormat.GetExtension(format)}";
            }

            activity?.SetTag("print.output_bytes", outputBytes.Length);
            stopwatch.Stop();
            HonuaTelemetry.SetSuccess(activity);
            HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);
            return new PrintExecution(outputBytes, contentType, fileName)
            {
                Warnings = CollectUnplacedLayerWarnings(webMap, resolvedLayers.Select(resolved => resolved.OperationalLayer))
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HonuaTelemetry.RecordException(activity, ex);
            throw;
        }
    }

    private static async Task<byte[]?> RenderMapFrameAsync(
        WebMapDefinition webMap,
        PrintLayoutTemplate template,
        int dpi,
        IReadOnlyList<ResolvedLayer> resolvedLayers,
        IFeatureReader featureReader,
        ILogger logger,
        CancellationToken cancellationToken,
        ICrsRegistry? crsRegistry = null,
        IServiceProvider? authorizationServices = null,
        string? tenantId = null)
    {
        var extent = webMap.MapOptions?.Extent;
        if (extent is null)
        {
            return null;
        }

        var (imageWidth, imageHeight) = ResolveOutputDimensions(webMap, template, dpi);

        // webMap.MapOptions is provably non-null here: extent above came from
        // webMap.MapOptions?.Extent and extent is not null. The compiler can't carry that
        // narrowing across statements, so the null-forgiving operator is safe.
        var extentSrid = ResolveExtentSrid(extent.SpatialReference, webMap.MapOptions!.SpatialReference);

        var renderExtent = new SkiaMapRenderer.RenderExtent(
            extent.Xmin, extent.Ymin, extent.Xmax, extent.Ymax);

        // When mapOptions.scale is specified, adjust the extent to render at that
        // scale centered on the original extent (per ExportWebMap spec).
        if (webMap.MapOptions.Scale is > 0)
        {
            var linearUnitFactor = await CoordinateTransformer.TryResolveLinearUnitFactorAsync(
                crsRegistry, extentSrid, cancellationToken).ConfigureAwait(false);
            renderExtent = CoordinateTransformer.AdjustExtentForScale(
                renderExtent, webMap.MapOptions.Scale.Value, imageWidth, imageHeight, dpi, extentSrid, linearUnitFactor);
        }
        else
        {
            renderExtent = PrintFrameGeometry.FitToFrame(renderExtent, imageWidth, imageHeight);
        }

        // Derived from the scale-adjusted extent so a mapOptions.scale request gates its styles at
        // the scale it actually renders at.
        var logicalFrame = PrintFrameGeometry.Logical(imageWidth, imageHeight, dpi);
        var renderZoom = RenderZoom.FromExtent(renderExtent, logicalFrame.ZoomWidth, logicalFrame.ZoomHeight, extentSrid);
        var transform = SkiaMapRenderer.BuildTransform(renderExtent, logicalFrame.Width, logicalFrame.Height);

        // Create a composite surface for all layers
        await using var frameLease = await AcquireRenderLeaseAsync(
            authorizationServices, (imageWidth, imageHeight), cancellationToken).ConfigureAwait(false);
        using var surface = CreateSurface(imageWidth, imageHeight);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.Scale(logicalFrame.CanvasScale);

        foreach (var resolved in resolvedLayers.Where(resolved => resolved.GeometryType is not MetadataV2GeometryType.None))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var renderGeometryType = resolved.GeometryType;

            var styleLayers = resolved.StyleLayers;

            // Query features for the (potentially scale-adjusted) render extent
            var serviceSrid = ResolveServiceSrid(resolved.Service, resolved.Resource);
            var spatialFilter = SpatialFilterHelpers.CreateBboxSpatialFilter(
                renderExtent.MinX, renderExtent.MinY, renderExtent.MaxX, renderExtent.MaxY, extentSrid);
            var featureQuery = new FeatureQuery
            {
                SpatialFilter = spatialFilter,
                SpatialReferenceSrid = serviceSrid,
                OutputSrid = extentSrid,
                Limit = MaxFeaturesPerLayer,
                SqlFilter = resolved.SqlFilter
            };
            // Render this layer's features directly onto the composite canvas
            using var opacityPaint = ResolveLayerOpacityAlpha(resolved.OperationalLayer.Opacity) is byte alpha
                ? new SKPaint { Color = SKColors.White.WithAlpha(alpha) }
                : null;
            var restoreCount = opacityPaint is null ? canvas.Save() : canvas.SaveLayer(opacityPaint);
            var source = new LayerFeatureSource
            {
                Reader = authorizationServices is null
                    ? featureReader
                    : await LayerFeatureReaders.ResolveAsync(authorizationServices, resolved.Source, cancellationToken).ConfigureAwait(false),
                LayerId = resolved.StorageLayerId,
                Publication = resolved.Source.Publication,
                Query = featureQuery
            };
            await foreach (var features in RasterMapRenderingPipeline.ReadDrawBatchesAsync(source, styleLayers, cancellationToken))
            {
                if (features.Length > 0)
                {
                    RasterMapRenderingPipeline.RenderLayerToCanvas(canvas, features, styleLayers, transform, renderGeometryType, renderZoom);
                }
            }

            canvas.RestoreToCount(restoreCount);
        }

        // Encode the composite map frame as PNG
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task<IReadOnlyList<ResolvedLayer>> MaterializeVisibleLayersAsync(
        WebMapDefinition webMap,
        IResourceValidator resourceValidator,
        IMetadataV2GraphProvider metadataGraphProvider,
        ILayerStyleCatalog styleCatalog,
        ClaimsPrincipal? callerPrincipal,
        IServiceProvider? authorizationServices,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var layers = new List<ResolvedLayer>();
        var styleSources = new RasterStyleSources(styleCatalog, authorizationServices?.GetService<IGeoServicesStyleConverter>());
        var snapshot = await metadataGraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var resolved in ResolveVisibleLayersAsync(
            webMap,
            resourceValidator,
            snapshot,
            callerPrincipal,
            authorizationServices,
            tenantId,
            cancellationToken))
        {
            // The map frame and the legend draw the same style, as MapServer export and legend do.
            var stylePlan = await RasterMapRenderingPipeline.GetRasterStylePlanAsync(
                styleSources, resolved.Resource, resolved.StorageLayerId, cancellationToken).ConfigureAwait(false);
            layers.Add(resolved with { StyleLayers = stylePlan.StyleLayers });
        }
        return layers;
    }

    private static async IAsyncEnumerable<ResolvedLayer> ResolveVisibleLayersAsync(
        WebMapDefinition webMap,
        IResourceValidator resourceValidator,
        MetadataV2GraphSnapshot snapshot,
        ClaimsPrincipal? callerPrincipal,
        IServiceProvider? authorizationServices,
        string? tenantId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var maxLayers = authorizationServices is not null
            ? MapLayerRequestLimit.Resolve(authorizationServices)
            : QueryLimits.DefaultMaxMapLayersPerRequest;
        var operationalLayers = webMap.OperationalLayers ?? [];
        if (operationalLayers.Length > maxLayers)
        {
            throw new PrintLayerLimitExceededException(maxLayers);
        }

        var resolvedCount = 0;
        foreach (var opLayer in operationalLayers.Where(opLayer => opLayer.Visibility != false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResolveLayerFromUrl(opLayer);
            var serviceName = ResolveServiceName(snapshot, opLayer, tenantId);
            if (serviceName is null) continue;

            var serviceResult = await resourceValidator.ValidateServiceV2Async(
                serviceName, cancellationToken);
            if (!serviceResult.IsValid || serviceResult.Resource is null) continue;

            var service = serviceResult.Resource;
            var targetLayers = opLayer.ResolvedLayerId.HasValue
                ? ResolveSinglePublication(snapshot, service.Metadata.Id, opLayer.ResolvedLayerId.Value)
                : ServiceSublayersBottomFirst(
                    snapshot,
                    snapshot.LayersServedThrough(service, (opLayer.ResolvedServiceType ?? ServiceProtocols.MapServer, tenantId)),
                    opLayer);

            foreach (var publication in targetLayers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resource = ResolveResource(snapshot, publication);
                if (!snapshot.IsRoutable(publication, opLayer.ResolvedServiceType ?? ServiceProtocols.MapServer)) continue;

                var storageLayerId = snapshot.ResolveStorageLayerId(publication)
                    ?? snapshot.ResolveStorageLayerId(resource!);
                if (!storageLayerId.HasValue) continue;

                if (callerPrincipal is null || authorizationServices is null)
                    throw new UnauthorizedAccessException("Print rendering requires a submitter and authorization services.");
                if (!MetadataV2TenantVisibility.IsVisibleToTenant(publication, resource, service, tenantId))
                    continue;
                var access = await AccessPolicyHelpers.EvaluateResourceAccessCoreAsync(
                    authorizationServices, callerPrincipal, tenantId, applyTenantScope: true,
                    resource!, service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false);
                if (!access.IsAllowed)
                    continue;

                if (++resolvedCount > maxLayers)
                {
                    throw new PrintLayerLimitExceededException(maxLayers);
                }

                var sqlFilter = await TranslateDefinitionExpressionAsync(
                    authorizationServices, (opLayer, publication, resource!), cancellationToken).ConfigureAwait(false);

                yield return new ResolvedLayer(
                    opLayer,
                    service,
                    publication,
                    resource!,
                    storageLayerId.Value,
                    resource!.ReadGeometryType(),
                    [])
                {
                    Snapshot = snapshot,
                    SqlFilter = sqlFilter
                };
            }
        }
    }

    private static IEnumerable<MetadataV2Layer> ResolveSinglePublication(
        MetadataV2GraphSnapshot snapshot,
        string serviceId,
        int layerIndex)
    {
        var publication = snapshot.FindPublicationByLayerIndex(serviceId, layerIndex);
        if (publication is not null)
        {
            yield return publication;
        }
    }

    private static MetadataV2Object? ResolveResource(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication)
        => snapshot.ResolveResource(publication);

    private static int ResolveServiceSrid(MetadataV2Service service, MetadataV2Object resource)
        => service.SpatialReference?.ResolveSrid()
            ?? resource.ReadSrid()
            ?? 4326;

    private readonly record struct ResolvedLayer(
        WebMapOperationalLayer OperationalLayer,
        MetadataV2Service Service,
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        int StorageLayerId,
        MetadataV2GeometryType GeometryType,
        MapLibreStyleLayer[] StyleLayers)
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }

        public SqlFragment? SqlFilter { get; init; }

        public MetadataV2ServiceLayerTriple Source
            => new(Service, Publication, Resource) { StorageLayerId = StorageLayerId, Snapshot = Snapshot };
    }

    private static byte[] RenderPdf(
        PrintLayoutTemplate template,
        int resolvedWidthPx,
        int resolvedHeightPx,
        byte[] mapFrameBytes,
        IReadOnlyList<LegendSwatchEntry>? legendEntries,
        string? titleText,
        string? attributionText,
        double scaleDenominator,
        int dpi)
    {
        using var stream = new MemoryStream();
        var metadata = new SKDocumentPdfMetadata
        {
            Title = titleText ?? "Map Export",
            Creator = "Honua Print Service",
            Producer = "Honua Server (SkiaSharp)"
        };

        using var document = SKDocument.CreatePdf(stream, metadata);

        // For MAP_ONLY, derive PDF page size from the resolved pixel dimensions.
        // PDF operates at 72 DPI natively, so convert pixels → points.
        float pageWidth, pageHeight;
        if (template.IsMapOnly)
        {
            pageWidth = resolvedWidthPx * 72f / dpi;
            pageHeight = resolvedHeightPx * 72f / dpi;
        }
        else
        {
            pageWidth = template.PageWidth;
            pageHeight = template.PageHeight;
        }

        using var pageCanvas = document.BeginPage(pageWidth, pageHeight);
        LayoutComposer.Compose(pageCanvas, template, mapFrameBytes, legendEntries,
            titleText, attributionText, scaleDenominator, 72); // PDF uses 72 DPI natively

        document.EndPage();
        document.Close();

        return stream.ToArray();
    }

    private static async ValueTask<FairShareLease> AcquireRenderLeaseAsync(
        IServiceProvider? services,
        (int Width, int Height) dimensions,
        CancellationToken cancellationToken)
    {
        var limiter = services?.GetService<RasterRenderCapacityLimiter>() ?? FallbackRenderLimiter;
        return await limiter.TryAcquireAsync(dimensions.Width, dimensions.Height, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new PrintRenderCapacityExceededException();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Maintainability",
        "CA1508:Avoid dead conditional code",
        Justification = "SkiaSharp returns null at runtime when unmanaged surface allocation fails despite non-null annotations.")]
    internal static SKSurface CreateSurface(int width, int height)
    {
        var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            throw new InvalidOperationException(
                $"Failed to allocate print render surface ({width}x{height}).");
        }

        return surface;
    }

    private static byte[] EncodeRaster(SKSurface surface, string format)
    {
        return SkiaMapRenderer.EncodeSurface(surface, format.ToUpperInvariant() switch
        {
            "JPG" => "jpg",
            _ => "png"
        });
    }

    internal static void ResolveLayerFromUrl(WebMapOperationalLayer layer)
    {
        if (string.IsNullOrWhiteSpace(layer.Url)) return;

        // .../rest/services/[{folder}/]{service}/MapServer|FeatureServer[/{layerId}]
        var url = layer.Url;
        var restIdx = url.IndexOf("/rest/services/", StringComparison.OrdinalIgnoreCase);
        if (restIdx < 0) return;

        var afterServices = url[(restIdx + "/rest/services/".Length)..];
        var segments = afterServices.Split(['/', '?'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();
        var typeIndex = Array.FindIndex(segments, segment =>
            segment.Equals("MapServer", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("FeatureServer", StringComparison.OrdinalIgnoreCase));
        if (typeIndex is not (1 or 2)) return;

        layer.ResolvedServiceType = segments[typeIndex].Equals(ServiceProtocols.MapServer, StringComparison.OrdinalIgnoreCase)
            ? ServiceProtocols.MapServer
            : ServiceProtocols.FeatureServer;
        layer.ResolvedFolderName = typeIndex == 2 ? segments[0] : null;
        layer.ResolvedServiceId = segments[typeIndex - 1];
        // A service-level URL leaves ResolvedLayerId null: "all default-visible layers" per ExportWebMap spec.
        layer.ResolvedLayerId = segments.Length > typeIndex + 1 && int.TryParse(segments[typeIndex + 1], out var layerId)
            ? layerId
            : null;
    }

    // Folder and renamed services resolve through their public path, as GeoServices routes do. Facets
    // sharing a path are told apart by the service type in the URL; the result is the facet's id.
    internal static string? ResolveServiceName(MetadataV2GraphSnapshot snapshot, WebMapOperationalLayer layer, string? tenantId)
    {
        if (layer.ResolvedServiceId is null)
        {
            return null;
        }

        var matches = MetadataV2ServicePaths.Resolve(snapshot.Graph, new MetadataV2ServicePathAlias
        {
            Tenant = tenantId,
            FolderName = layer.ResolvedFolderName,
            PublicName = layer.ResolvedServiceId
        });
        var protocol = layer.ResolvedServiceType ?? string.Empty;
        var forType = matches.Where(service => ServiceProtocols.IsProtocolEnabled(service, protocol)).ToArray();
        var preferred = forType.Length > 1
            ? forType.Where(service => snapshot.Index.PublicationsByService[service.Metadata.Id]
                .Any(publication => snapshot.IsRoutable(publication)
                    && ServiceProtocols.IsPreferredPublicationType(protocol, publication.PublicationType))).ToArray()
            : [];
        var candidates = preferred.Length == 1 ? preferred : forType.Length > 0 ? forType : matches;
        return candidates.Count switch
        {
            1 => candidates[0].Metadata.Id,
            0 when layer.ResolvedFolderName is null => layer.ResolvedServiceId,
            _ => null
        };
    }

    // A visible layer that draws nothing is reported. Absent and withheld layers share one message,
    // so the warning does not reveal which services exist.
    internal static PrintJobMessage[] CollectUnplacedLayerWarnings(WebMapDefinition webMap, IEnumerable<WebMapOperationalLayer> placedLayers)
    {
        var placed = placedLayers.ToHashSet(ReferenceEqualityComparer.Instance);
        return (webMap.OperationalLayers ?? [])
            .Where(layer => layer.Visibility != false && !placed.Contains(layer))
            .Select(layer => new PrintJobMessage
            {
                Type = "esriJobMessageTypeWarning",
                Description = $"Operational layer '{layer.Title ?? layer.Id ?? layer.Url}' was not found or is not available, and was omitted from the output."
            })
            .ToArray();
    }

    internal static WebMapDefinition? ParseWebMapJson(string? webMapJson)
    {
        if (string.IsNullOrWhiteSpace(webMapJson)) return null;

        try
        {
            return JsonSerializer.Deserialize(webMapJson, PrintingToolsJsonContext.Default.WebMapDefinition);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string ResolveFormat(string? format) =>
        string.IsNullOrWhiteSpace(format) ? PrintOutputFormat.Png32 : format.Trim();

    internal static int ResolveDpi(WebMapDefinition? webMap)
    {
        var dpi = webMap?.ExportOptions?.Dpi ?? DefaultDpi;
        return Math.Clamp(dpi, 72, MaxDpi);
    }

    private static (int Width, int Height) ResolveOutputDimensions(WebMapDefinition webMap, PrintLayoutTemplate template, int dpi)
    {
        var outputSize = webMap.ExportOptions?.OutputSize;
        if (template.IsMapOnly && outputSize is { Length: >= 2 } && outputSize[0] > 0 && outputSize[1] > 0)
        {
            // Spec: outputSize is [width, height] — clamp to MaxOutputDimension per MapServer parity
            return (Math.Clamp(outputSize[0], 1, MaxOutputDimension),
                    Math.Clamp(outputSize[1], 1, MaxOutputDimension));
        }

        if (template.IsMapOnly && outputSize is [> 0])
        {
            var clampedW = Math.Clamp(outputSize[0], 1, MaxOutputDimension);
            // Single-element fallback: derive height from extent aspect ratio
            var extent = webMap.MapOptions?.Extent;
            if (extent is not null)
            {
                var extentWidth = extent.Xmax - extent.Xmin;
                var extentHeight = extent.Ymax - extent.Ymin;
                var aspect = extentWidth > 0 ? extentHeight / extentWidth : 1.0;
                return (clampedW, Math.Clamp(Math.Max(1, (int)(clampedW * aspect)), 1, MaxOutputDimension));
            }

            return (clampedW, clampedW);
        }

        return ((int)(template.MapFrame.Width * dpi / 72f), (int)(template.MapFrame.Height * dpi / 72f));
    }

    private static async Task<double> CalculateScaleDenominatorAsync(
        WebMapDefinition webMap,
        PrintLayoutTemplate template,
        int dpi,
        ICrsRegistry? crsRegistry,
        CancellationToken cancellationToken)
    {
        var extent = webMap.MapOptions?.Extent;
        if (extent is null) return 0;

        var renderExtent = new SkiaMapRenderer.RenderExtent(
            extent.Xmin, extent.Ymin, extent.Xmax, extent.Ymax);
        // webMap.MapOptions is provably non-null here: extent above came from
        // webMap.MapOptions?.Extent and extent is not null. The compiler can't carry that
        // narrowing across statements, so the null-forgiving operator is safe.
        var srid = ResolveExtentSrid(extent.SpatialReference, webMap.MapOptions!.SpatialReference);
        if (webMap.MapOptions.Scale is > 0)
        {
            return PrintFrameGeometry.GroundScaleDenominator(webMap.MapOptions.Scale.Value, renderExtent, srid);
        }

        var imageWidth = (int)(template.MapFrame.Width * dpi / 72f);
        var imageHeight = (int)(template.MapFrame.Height * dpi / 72f);
        renderExtent = PrintFrameGeometry.FitToFrame(renderExtent, imageWidth, imageHeight);
        var linearUnitFactor = await CoordinateTransformer.TryResolveLinearUnitFactorAsync(
            crsRegistry, srid, cancellationToken).ConfigureAwait(false);
        var mapScale = CoordinateTransformer.CalculateScaleDenominator(renderExtent, imageWidth, dpi, srid, linearUnitFactor);
        return PrintFrameGeometry.GroundScaleDenominator(mapScale, renderExtent, srid);
    }

    // The latest EPSG code is preferred over a GSR well-known id, and Web Mercator aliases resolve to EPSG:3857.
    internal static int ResolveExtentSrid(WebMapSpatialReference? spatialReference, WebMapSpatialReference? mapLevelSr = null)
    {
        var srid = spatialReference?.LatestWkid ?? spatialReference?.Wkid
            ?? mapLevelSr?.LatestWkid ?? mapLevelSr?.Wkid
            ?? 4326;
        return SpatialReferenceExtensions.NormalizeWebMercatorSrid(srid);
    }

    internal static string? ValidateOperationalLayerCount(WebMapDefinition webMap, int maxLayers)
    {
        var count = webMap.OperationalLayers?.Length ?? 0;
        return count > maxLayers
            ? $"Print request exceeds the maximum allowed operational layers ({maxLayers})."
            : null;
    }

    internal static byte? ResolveLayerOpacityAlpha(double? rawOpacity)
    {
        if (rawOpacity is not double opacity || !double.IsFinite(opacity) || opacity >= 1.0)
        {
            return null;
        }

        return (byte)(Math.Clamp(opacity, 0.0, 1.0) * 255);
    }

    internal static string? ValidateWebMapExtent(WebMapDefinition webMap)
    {
        var extent = webMap.MapOptions?.Extent;
        if (extent is null)
            return "Web map definition must include mapOptions.extent.";

        if (!double.IsFinite(extent.Xmin) || !double.IsFinite(extent.Ymin) ||
            !double.IsFinite(extent.Xmax) || !double.IsFinite(extent.Ymax))
            return "Web map extent coordinates must be finite numbers.";

        if (extent.Xmin >= extent.Xmax || extent.Ymin >= extent.Ymax)
            return "Web map extent must have xmin < xmax and ymin < ymax.";

        if (webMap.MapOptions?.Scale is double scale && !double.IsFinite(scale))
            return "Web map scale must be a finite number.";

        var sr = extent.SpatialReference;
        // If a spatial reference is provided with only WKT (no WKID), we cannot
        // reliably resolve the SRID without a database lookup. Reject early rather
        // than silently defaulting to EPSG:4326.
        if (sr is not null && sr.Wkid is null && sr.LatestWkid is null && !string.IsNullOrWhiteSpace(sr.Wkt))
            return "Spatial reference with only WKT is not supported for print requests. Provide wkid or latestWkid.";

        // Apply the same check to the map-level spatial reference which is used as
        // fallback when the extent has no SR (see ResolveExtentSrid).  Without this
        // guard a WKT-only map-level SR silently defaults to EPSG:4326.
        // webMap.MapOptions is provably non-null here: extent above came from
        // webMap.MapOptions?.Extent and extent is not null. The compiler can't carry that
        // narrowing across statements, so the null-forgiving operator is safe.
        var mapSr = webMap.MapOptions!.SpatialReference;
        if (mapSr is not null && mapSr.Wkid is null && mapSr.LatestWkid is null && !string.IsNullOrWhiteSpace(mapSr.Wkt))
            return "Map-level spatial reference with only WKT is not supported for print requests. Provide wkid or latestWkid.";

        return null;
    }

    // A map-only export requires outputSize.
    internal static string? ValidateMapOnlyOutputSize(WebMapDefinition webMap, string templateName)
    {
        if (!LayoutTemplateRegistry.TryGetTemplate(templateName, out var template))
            return null;

        if (!template.IsMapOnly)
            return null;

        var outputSize = webMap.ExportOptions?.OutputSize;
        if (outputSize is { Length: >= 2 } && outputSize[0] > 0 && outputSize[1] > 0)
        {
            if (outputSize[0] > MaxOutputDimension || outputSize[1] > MaxOutputDimension)
                return $"outputSize dimensions must not exceed {MaxOutputDimension}. Requested: [{outputSize[0]}, {outputSize[1]}].";
            return null;
        }

        if (outputSize is [> 0])
        {
            if (outputSize[0] > MaxOutputDimension)
                return $"outputSize width must not exceed {MaxOutputDimension}. Requested: {outputSize[0]}.";
            return null;
        }

        return "exportOptions.outputSize is required when Layout_Template is MAP_ONLY.";
    }

    internal static string? ValidateEdition(
        PrintLayoutTemplate? resolvedTemplate,
        string format,
        HonuaEdition edition,
        ILogger logger)
    {
        if (resolvedTemplate is null)
        {
            return null; // Template validation handled separately
        }

        if (edition >= HonuaEdition.Pro) return null;

        if (!resolvedTemplate.IsMapOnly)
        {
            PrintingToolsLog.EditionGateBlocked(logger, "layout_template");
            return "Layout templates require Pro edition or higher.";
        }

        if (format.Equals(PrintOutputFormat.Pdf, StringComparison.OrdinalIgnoreCase))
        {
            PrintingToolsLog.EditionGateBlocked(logger, "pdf_output");
            return "PDF output requires Pro edition or higher.";
        }

        return null;
    }

    internal static PrintJobMessage[] CollectWarnings(WebMapDefinition webMap, ILogger logger)
    {
        var warnings = new List<PrintJobMessage>();

        if (webMap.BaseMap is { } bm && bm.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            PrintingToolsLog.BaseMapNotSupported(logger);
            warnings.Add(new PrintJobMessage
            {
                Type = "esriJobMessageTypeWarning",
                Description = "The baseMap element is not supported and was omitted from the output. Only operationalLayers resolved to local services are rendered."
            });
        }

        warnings.AddRange(CollectDrawingInfoOverrideWarnings(webMap));
        return [.. warnings];
    }

}

internal sealed record PrintExecution(byte[] OutputBytes, string ContentType, string FileName)
{
    public PrintJobMessage[] Warnings { get; init; } = [];
}

// A print the request itself makes impossible: reported to the caller, not logged as a server failure.
internal abstract class PrintRequestRejectedException(string message) : Exception(message);

internal sealed class PrintLayerLimitExceededException(int maxLayers)
    : PrintRequestRejectedException($"Print request exceeds the maximum allowed layers ({maxLayers}).");

internal sealed class PrintLayerFilterRejectedException(string layerLabel, string reason)
    : PrintRequestRejectedException($"Operational layer '{layerLabel}' has an invalid definitionExpression: {reason}");
