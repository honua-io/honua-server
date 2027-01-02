// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Primitives;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private const int DefaultLegendSwatchWidth = 20;
    private const int DefaultLegendSwatchHeight = 20;

    // Legend swatches are tiny by convention (GSR emits 20x20). A hard ceiling keeps
    // an anonymous GET from allocating arbitrarily large Skia surfaces per style layer.
    private const int MaxLegendSwatchDimension = 512;
    internal const int MaxLegendEntriesPerLayer = 64;
    internal const int MaxLegendEntriesPerRequest = 256;

    private sealed record LegendLayerDescriptor(
        int LayerId,
        int StyleLayerId,
        string LayerName,
        MetadataV2GeometryType GeometryType,
        double? MinScale,
        double? MaxScale,
        MetadataV2Object Resource,
        string? DrawingInfoJson = null);

    private static async Task<IResult> HandleLegend(HttpContext context)
    {
        var (values, readError) = await TryReadMapServerRequestValuesAsync(context).ConfigureAwait(false);
        if (values == null)
        {
            if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        if (!TryValidateMetadataFormat(values, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, formatError ?? "Output format is not supported.");
        }

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Honua.Server.MapServerEndpoints");
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        using var scope = HonuaTelemetryScope.StartFeature(
            "legend",
            HonuaTelemetry.Protocols.MapServer,
            "*");
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "legend");

        MapServerLog.LegendRequested(logger, serviceId);

        try
        {
            return await HandleLegendCoreAsync(context, serviceId, values, logger, scope, cancellationToken);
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
            MapServerLog.LegendFailed(logger, serviceId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "MapServer legend failed.");
        }
    }

    private static async Task<IResult> HandleLegendCoreAsync(
        HttpContext context,
        string serviceId,
        Dictionary<string, StringValues> values,
        ILogger logger,
        HonuaTelemetryScope scope,
        CancellationToken cancellationToken)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            ServiceProtocols.MapServer,
            context,
            cancellationToken: cancellationToken);
        if (!serviceResult.IsValid)
        {
            return serviceResult.ErrorResult!;
        }

        var service = serviceResult.Service!;
        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var legendLayerDescriptors = ResolveLegendLayers(snapshot, service, context);

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            legendLayerDescriptors.Select(static layer => layer.Resource),
            service,
            AuthorizationOperation.Metadata,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(legendLayerDescriptors.Select(static layer => layer.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        if (!TryParseLegendSwatchSize(GetValue(values, "size"), out var swatchWidth, out var swatchHeight, out var sizeError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, sizeError ?? "Invalid size parameter.");
        }

        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        var dynamicLayerResolver = CreateDynamicLayerSourceResolver(
            context,
            snapshot,
            legendLayerDescriptors.Select(static layer => new DynamicLayerCandidate(layer.LayerId, layer.Resource)));
        if (!TryParseDynamicLayers(GetValue(values, "dynamicLayers"), dynamicLayerResolver, queryValidator, out var dynamicLayers, out var dynamicLayersError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                dynamicLayersError ?? "Invalid dynamicLayers parameter.");
        }

        LegendLayerDescriptor[] visibleLayers;
        if (dynamicLayers.Count > 0)
        {
            var layerLookup = legendLayerDescriptors.ToDictionary(static layer => layer.LayerId);
            visibleLayers = dynamicLayers
                .Where(dynamicLayer => layerLookup.ContainsKey(dynamicLayer.MapLayerId))
                .Select(dynamicLayer => layerLookup[dynamicLayer.MapLayerId] with
                {
                    LayerId = dynamicLayer.Id,
                    DrawingInfoJson = dynamicLayer.DrawingInfoJson
                })
                .Where(layer => access.IsAccessible(layer.Resource))
                .ToArray();
        }
        else
        {
            visibleLayers = legendLayerDescriptors
                .Where(layer => access.IsAccessible(layer.Resource))
                .ToArray();
        }

        if (!TryValidateDynamicLayerLegendLimits(visibleLayers, out var legendLimitError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, legendLimitError!);
        }

        RasterAdmissionLeaseScope? renderLease = null;
        if (visibleLayers.Length > 0)
        {
            var (lease, renderError) = await HeavyWorkAdmissionHttpResults
                .TryAcquireCombinedRenderLeaseAsync(
                    context,
                    ("mapserver.legend", swatchWidth, swatchHeight),
                    (null, cancellationToken))
                .ConfigureAwait(false);
            if (renderError is not null)
            {
                return renderError;
            }

            renderLease = lease;
        }

        await using var renderLeaseScope = renderLease;

        var geoServicesStyleConverter = context.RequestServices.GetRequiredService<IGeoServicesStyleConverter>();
        var styleSources = new RasterStyleSources(
            context.RequestServices.GetRequiredService<ILayerStyleCatalog>(), geoServicesStyleConverter);
        var legendLayers = new List<LegendLayerInfo>();
        var remainingEntries = MaxLegendEntriesPerRequest;
        var responseTruncated = false;

        foreach (var layer in visibleLayers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A layer refused to the caller is left out of the legend, as it is left out of the layer listings.
            if (await WithheldFieldNamesUnlessRefusedAsync(context, layer.Resource, cancellationToken)
                    .ConfigureAwait(false) is not { } withheldFields)
            {
                continue;
            }

            MapLibreStyleLayer[] styleLayers;
            if (layer.DrawingInfoJson is { } dynamicDrawingInfoJson)
            {
                if (!TryConvertDynamicLayerDrawingInfo(
                        layer.LayerId,
                        dynamicDrawingInfoJson,
                        layer.StyleLayerId,
                        layer.LayerName,
                        layer.GeometryType,
                        geoServicesStyleConverter,
                        out var dynamicMapLibreStyleJson,
                        out var dynamicStyleError))
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        dynamicStyleError ?? "Invalid dynamicLayers drawingInfo renderer.");
                }

                styleLayers = StyleTranslator.ParseStyleLayers(dynamicMapLibreStyleJson);
            }
            else
            {
                // Same style source as export, so the legend matches the drawn map.
                var stylePlan = await GetRasterStylePlanAsync(styleSources, layer.Resource, layer.StyleLayerId, cancellationToken)
                    .ConfigureAwait(false);
                styleLayers = stylePlan.StyleLayers;
            }

            var layerBudget = Math.Min(MaxLegendEntriesPerLayer, remainingEntries);
            var layerResult = BuildLayerLegendEntries(layer, styleLayers, new LegendRenderOptions
            {
                WithheldFields = withheldFields,
                StyleConverter = geoServicesStyleConverter,
                Snapshot = snapshot,
                SwatchWidth = swatchWidth,
                SwatchHeight = swatchHeight,
                MaxEntries = layerBudget,
                CancellationToken = cancellationToken,
            });
            if (layerResult.Error is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, layerResult.Error);
            }

            if (layerResult.Truncated)
            {
                responseTruncated = true;
                MapServerLog.LegendTruncated(logger, serviceId, layer.LayerId, layerBudget);
            }

            remainingEntries = Math.Max(0, remainingEntries - layerResult.Entries.Count);
            legendLayers.Add(CreateLegendLayerInfo(layer, layerResult));
        }

        MapServerLog.LegendCompleted(logger, serviceId, legendLayers.Count);
        scope.SetSuccess(legendLayers.Count);

        var response = new LegendResponse { Layers = [.. legendLayers], Truncated = responseTruncated ? true : null };
        return Results.Json(response, MapServerJsonContext.Default.LegendResponse, contentType: "application/json");
    }

    // Null when the caller's field-mask policy refuses the layer.
    private static async Task<IReadOnlySet<string>?> WithheldFieldNamesUnlessRefusedAsync(
        HttpContext context,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        try
        {
            return await GeoServicesWithheldFields.WithheldFieldNamesAsync(context, resource, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException)
        {
            return null;
        }
    }

    private static LegendLayerDescriptor[] ResolveLegendLayers(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext context)
    {
        var descriptors = new List<LegendLayerDescriptor>();
        foreach (var publication in MapServerPublicationResolver.ResolveLayerPublications(snapshot, service, TenantScopeHelpers.ResolveRequestTenantId(context)))
        {
            if (publication.LayerIndex is not int layerId)
            {
                continue;
            }

            var resource = snapshot.ResolveResource(publication);
            if (resource is null)
            {
                continue;
            }

            var styleLayerId = snapshot.ResolveStorageLayerId(publication)
                ?? snapshot.ResolveStorageLayerId(resource)
                ?? layerId;

            descriptors.Add(new LegendLayerDescriptor(
                layerId,
                styleLayerId,
                string.IsNullOrWhiteSpace(resource.Metadata.Name)
                    ? publication.Metadata.Name
                    : resource.Metadata.Name,
                resource.ReadGeometryType(),
                resource.Display?.MinScale,
                resource.Display?.MaxScale,
                resource));
        }

        return [.. descriptors.OrderBy(static layer => layer.LayerId)];
    }

    private static bool TryParseLegendSwatchSize(
        string? sizeValue,
        out int width,
        out int height,
        out string? error)
    {
        width = DefaultLegendSwatchWidth;
        height = DefaultLegendSwatchHeight;
        error = null;

        if (!string.IsNullOrWhiteSpace(sizeValue))
        {
            var parts = sizeValue.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
            {
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width) ||
                    width <= 0 || width > MaxLegendSwatchDimension)
                {
                    error = $"Invalid size width. Expected an integer between 1 and {MaxLegendSwatchDimension}.";
                    return false;
                }

                if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height) ||
                    height <= 0 || height > MaxLegendSwatchDimension)
                {
                    error = $"Invalid size height. Expected an integer between 1 and {MaxLegendSwatchDimension}.";
                    return false;
                }
            }
            else if (parts.Length == 1)
            {
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width) ||
                    width <= 0 || width > MaxLegendSwatchDimension)
                {
                    error = $"Invalid size parameter. Expected an integer between 1 and {MaxLegendSwatchDimension}.";
                    return false;
                }

                height = width;
            }
            else
            {
                error = "Invalid size parameter. Expected format: size or width,height.";
                return false;
            }
        }

        return true;
    }

    // How one request draws its legend: the fields withheld from the caller for this layer and the swatch size.
    private sealed record LegendRenderOptions
    {
        public required IReadOnlySet<string> WithheldFields { get; init; }

        public required IGeoServicesStyleConverter StyleConverter { get; init; }

        public required MetadataV2GraphSnapshot Snapshot { get; init; }

        public required int SwatchWidth { get; init; }

        public required int SwatchHeight { get; init; }

        public int MaxEntries { get; init; } = MaxLegendEntriesPerLayer;

        public CancellationToken CancellationToken { get; init; }
    }

    private readonly record struct LayerLegendResult(List<LegendEntry> Entries, string? Error)
    {
        public bool Truncated { get; init; }
    }

    private static LegendLayerInfo CreateLegendLayerInfo(LegendLayerDescriptor layer, LayerLegendResult result)
        => new()
        {
            LayerId = layer.LayerId,
            LayerName = layer.LayerName,
            LayerType = MapGeometryTypeToLayerType(layer.GeometryType),
            MinScale = layer.MinScale,
            MaxScale = layer.MaxScale,
            Legend = [.. result.Entries],
            Truncated = result.Truncated ? true : null
        };

    internal static bool TryValidateDynamicLayerLegendLimits(
        string?[] dynamicDrawingInfoJsons,
        out string? error)
    {
        error = null;
        var totalEntries = 0;

        foreach (var drawingInfoJson in dynamicDrawingInfoJsons)
        {
            if (string.IsNullOrWhiteSpace(drawingInfoJson))
            {
                continue;
            }

            var layerEntries = CountClassifiedRendererEntries(drawingInfoJson);
            if (layerEntries > MaxLegendEntriesPerLayer)
            {
                error = $"dynamicLayers renderer contains {layerEntries.ToString(CultureInfo.InvariantCulture)} legend entries, exceeding the maximum of {MaxLegendEntriesPerLayer.ToString(CultureInfo.InvariantCulture)} per layer.";
                return false;
            }

            totalEntries += Math.Max(1, layerEntries);
            if (totalEntries > MaxLegendEntriesPerRequest)
            {
                error = $"Legend request exceeds the maximum of {MaxLegendEntriesPerRequest.ToString(CultureInfo.InvariantCulture)} total entries.";
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateDynamicLayerLegendLimits(
        LegendLayerDescriptor[] visibleLayers,
        out string? error)
    {
        var drawingInfos = new string?[visibleLayers.Length];
        for (var i = 0; i < visibleLayers.Length; i++)
        {
            drawingInfos[i] = visibleLayers[i].DrawingInfoJson;
        }

        return TryValidateDynamicLayerLegendLimits(drawingInfos, out error);
    }

    private static int CountClassifiedRendererEntries(string drawingInfoJson)
    {
        try
        {
            using var document = JsonDocument.Parse(drawingInfoJson);
            if (GetClassifiedRendererInfos(document.RootElement) is not { } classified)
            {
                return 0;
            }

            var count = classified.Infos.GetArrayLength();
            if (classified.Renderer.TryGetProperty("defaultSymbol", out var defaultSymbol) &&
                defaultSymbol.ValueKind == JsonValueKind.Object)
            {
                count++;
            }

            return count;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static (JsonElement Renderer, JsonElement Infos)? GetClassifiedRendererInfos(JsonElement root)
    {
        // A caller-supplied renderer type that is not a string names no classified renderer.
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("renderer", out var renderer) ||
            renderer.ValueKind != JsonValueKind.Object ||
            !renderer.TryGetProperty("type", out var typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var infosProperty = typeElement.GetString() switch
        {
            "uniqueValue" => "uniqueValueInfos",
            "classBreaks" => "classBreakInfos",
            _ => null
        };
        return infosProperty is not null &&
               renderer.TryGetProperty(infosProperty, out var infos) &&
               infos.ValueKind == JsonValueKind.Array
            ? (renderer, infos)
            : null;
    }

    // A request's own dynamic renderer lists the classes the caller supplied; a saved renderer or style
    // keyed on a field withheld from this caller lists no class values of that field.
    private static LayerLegendResult BuildLayerLegendEntries(
        LegendLayerDescriptor layer,
        MapLibreStyleLayer[] styleLayers,
        LegendRenderOptions options)
    {
        if (options.MaxEntries <= 0)
        {
            return new LayerLegendResult([], null) { Truncated = true };
        }

        if (layer.DrawingInfoJson is { } drawingInfoJson &&
            TryBuildClassifiedRendererEntries(drawingInfoJson, layer, options) is { } classified)
        {
            return classified;
        }

        return (layer.DrawingInfoJson is null
                ? TryBuildAdvertisedClassifiedRendererEntries(layer, options)
                : null)
            ?? BuildLegendEntries(styleLayers, layer.GeometryType, options);
    }

    private static LayerLegendResult BuildLegendEntries(
        MapLibreStyleLayer[] styleLayers,
        MetadataV2GeometryType geometryType,
        LegendRenderOptions options)
    {
        var entries = new List<LegendEntry>();
        if (options.MaxEntries <= 0)
        {
            return new LayerLegendResult(entries, null) { Truncated = true };
        }

        if (styleLayers.Length == 0)
        {
            options.CancellationToken.ThrowIfCancellationRequested();

            // Generate default legend swatch
            var defaultSwatch = SkiaMapRenderer.RenderLegendSwatch(
                new MapLibreStyleLayer { Type = "default" },
                geometryType,
                options.SwatchWidth,
                options.SwatchHeight);

            entries.Add(new LegendEntry
            {
                Label = "Default",
                ImageData = Convert.ToBase64String(defaultSwatch),
                ContentType = "image/png",
                Width = options.SwatchWidth,
                Height = options.SwatchHeight
            });

            return new LayerLegendResult(entries, null);
        }

        var truncated = false;
        foreach (var styleLayer in styleLayers)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            if (styleLayer.Type == null || styleLayer.Type == "background")
            {
                continue;
            }

            var classes = LegendClassifier.Classify(styleLayer, options.WithheldFields);
            foreach (var legendClass in classes.Classes)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= options.MaxEntries)
                {
                    truncated = true;
                    break;
                }

                var swatchBytes = SkiaMapRenderer.RenderLegendSwatch(
                    styleLayer,
                    geometryType,
                    options.SwatchWidth,
                    options.SwatchHeight,
                    legendClass.Properties);

                entries.Add(new LegendEntry
                {
                    Label = legendClass.Label,
                    Values = classes.IsDataDriven
                        ? [.. legendClass.Properties.Values.Select(FormatLegendValue)]
                        : null,
                    ImageData = Convert.ToBase64String(swatchBytes),
                    ContentType = "image/png",
                    Width = options.SwatchWidth,
                    Height = options.SwatchHeight
                });
            }

            if (truncated)
            {
                break;
            }
        }

        return new LayerLegendResult(entries, null) { Truncated = truncated };
    }

    // The classes of the drawingInfo the layer advertises, with its class labels, so the legend lists
    // what MapServer and FeatureServer clients read. A saved presentation the map cannot draw, a
    // renderer naming a withheld field, or one that is not classified falls back to the drawn style's
    // entries rather than failing the request.
    private static LayerLegendResult? TryBuildAdvertisedClassifiedRendererEntries(
        LegendLayerDescriptor layer,
        LegendRenderOptions options)
    {
        if (GeoServicesLayerDrawingInfo.ResolveAuthored(layer.Resource, options.Snapshot) is not { } drawingInfo
            || GeoServicesWithheldFields.NamesWithheldField(drawingInfo, options.WithheldFields)
            || (TryGetSavedDrawingInfo(layer.Resource, out _)
                && ResolveSavedDrawingInfoMapLibreStyle(layer.Resource, layer.StyleLayerId, options.StyleConverter) is null))
        {
            return null;
        }

        return TryBuildClassifiedRendererEntries(drawingInfo.GetRawText(), layer, options) is { Error: null } result
            ? result
            : null;
    }

    private static LayerLegendResult? TryBuildClassifiedRendererEntries(
        string drawingInfoJson,
        LegendLayerDescriptor layer,
        LegendRenderOptions options)
    {
        using var document = JsonDocument.Parse(drawingInfoJson);
        if (GetClassifiedRendererInfos(document.RootElement) is not var (renderer, infos))
        {
            return null;
        }

        var rendererType = renderer.GetProperty("type").GetString();
        var entries = new List<LegendEntry>();
        var truncated = false;
        foreach (var info in infos.EnumerateArray())
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            if (info.ValueKind != JsonValueKind.Object ||
                !info.TryGetProperty("symbol", out var symbol) ||
                symbol.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (entries.Count >= options.MaxEntries)
            {
                truncated = true;
                break;
            }

            var simpleDrawingInfo = BuildSimpleDrawingInfo(symbol);
            if (!TryConvertDynamicLayerDrawingInfo(
                    layer.LayerId,
                    simpleDrawingInfo,
                    layer.StyleLayerId,
                    layer.LayerName,
                    layer.GeometryType,
                    options.StyleConverter,
                    out var simpleStyleJson,
                    out var error))
            {
                return new LayerLegendResult([], error);
            }

            var styleLayer = SelectLegendStyleLayer(
                StyleTranslator.ParseStyleLayers(simpleStyleJson),
                layer.GeometryType);
            if (styleLayer is null)
            {
                continue;
            }

            var valueProperty = string.Equals(rendererType, "uniqueValue", StringComparison.Ordinal)
                ? "value"
                : "classMaxValue";
            var value = info.TryGetProperty(valueProperty, out var valueElement)
                ? FormatLegendValue(valueElement)
                : string.Empty;
            var label = info.TryGetProperty("label", out var labelElement) && labelElement.ValueKind == JsonValueKind.String
                ? labelElement.GetString()
                : value;
            var swatchBytes = SkiaMapRenderer.RenderLegendSwatch(
                styleLayer,
                layer.GeometryType,
                options.SwatchWidth,
                options.SwatchHeight);
            entries.Add(new LegendEntry
            {
                Label = label,
                Values = string.Equals(rendererType, "uniqueValue", StringComparison.Ordinal) ? [value] : null,
                ImageData = Convert.ToBase64String(swatchBytes),
                ContentType = "image/png",
                Width = options.SwatchWidth,
                Height = options.SwatchHeight
            });
        }

        if (renderer.TryGetProperty("defaultSymbol", out var defaultSymbol) &&
            defaultSymbol.ValueKind == JsonValueKind.Object)
        {
            if (entries.Count >= options.MaxEntries)
            {
                truncated = true;
            }
            else
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                var simpleDrawingInfo = BuildSimpleDrawingInfo(defaultSymbol);
                if (!TryConvertDynamicLayerDrawingInfo(
                        layer.LayerId,
                        simpleDrawingInfo,
                        layer.StyleLayerId,
                        layer.LayerName,
                        layer.GeometryType,
                        options.StyleConverter,
                        out var simpleStyleJson,
                        out var error))
                {
                    return new LayerLegendResult([], error);
                }

                var styleLayer = SelectLegendStyleLayer(
                    StyleTranslator.ParseStyleLayers(simpleStyleJson),
                    layer.GeometryType);
                if (styleLayer is not null)
                {
                    var defaultLabel = renderer.TryGetProperty("defaultLabel", out var defaultLabelElement) &&
                                       defaultLabelElement.ValueKind == JsonValueKind.String
                        ? defaultLabelElement.GetString()
                        : "Other";
                    var swatchBytes = SkiaMapRenderer.RenderLegendSwatch(
                        styleLayer,
                        layer.GeometryType,
                        options.SwatchWidth,
                        options.SwatchHeight);
                    entries.Add(new LegendEntry
                    {
                        Label = defaultLabel,
                        ImageData = Convert.ToBase64String(swatchBytes),
                        ContentType = "image/png",
                        Width = options.SwatchWidth,
                        Height = options.SwatchHeight
                    });
                }
            }
        }

        return entries.Count > 0 || truncated
            ? new LayerLegendResult(entries, null) { Truncated = truncated }
            : null;
    }

    private static string BuildSimpleDrawingInfo(JsonElement symbol)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("renderer");
            writer.WriteStartObject();
            writer.WriteString("type", "simple");
            writer.WritePropertyName("symbol");
            symbol.WriteTo(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static MapLibreStyleLayer? SelectLegendStyleLayer(
        MapLibreStyleLayer[] styleLayers,
        MetadataV2GeometryType geometryType)
    {
        var preferredType = geometryType switch
        {
            MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint => "circle",
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString => "line",
            MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon => "fill",
            _ => null
        };
        return styleLayers.FirstOrDefault(layer => string.Equals(layer.Type, preferredType, StringComparison.Ordinal))
            ?? styleLayers.FirstOrDefault(static layer => layer.Type is not null and not "background");
    }

    private static string FormatLegendValue(object? value)
        => value switch
        {
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
            JsonElement element => element.ToString(),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value?.ToString() ?? string.Empty
        };

    private static string? MapGeometryTypeToLayerType(MetadataV2GeometryType geometryType)
    {
        return geometryType switch
        {
            MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint => "Feature Layer",
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString => "Feature Layer",
            MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon => "Feature Layer",
            _ => "Feature Layer"
        };
    }
}
