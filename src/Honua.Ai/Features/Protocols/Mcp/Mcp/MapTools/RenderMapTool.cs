// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Provenance;
using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Ai.Protocols.Mcp.MapTools;

internal sealed class RenderMapTool : IMcpTool
{
    public const string ToolName = "honua_render_map";

    private readonly ILogger<RenderMapTool> _logger;

    public RenderMapTool(ILogger<RenderMapTool> logger)
    {
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Render map",
        Description = "Render a map image (PNG) for one or more published layers over a bbox. Layers draw bottom-to-top. Width/height are capped at 1024 px. "
            + "By default the result is a fetchable artifact reference (resource_link href) with the image dimensions and byte size in text — NOT an inline base64 image — so a multi-megabyte render never floods the model context. "
            + "Set maxInlineBytes to opt into inlining the base64 PNG when the encoded image is at or below that size. "
            + "Each layer renders with its currently applied style (the primary style bound by honua_apply_style_preset; discover presets with honua_get_style), or, when none is applied, its saved layer presentation (drawingInfo override) or else its stored default style. "
            + "Each entry in layers reports styleId and styleRendering: 'applied' (the applied style was drawn), 'default' (no applied style; the saved layer presentation or stored default drawn), or 'unsupported-style-construct' (unsupportedStyleConstructs lists what was not drawn; the server rasterizes MapLibre fill, line, circle, and symbol (with icon-image) layers). "
            + "To render analysis results as a styled map: run the analysis, then honua_publish_result to promote the result to a serviceId/serviceLayerIndex, then optionally honua_apply_style_preset, then render that layer here.",
        InputSchema = MapToolSchemas.RenderMapArgumentSchema,
        OutputSchema = McpToolOutputSchemas.RenderMapOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Render map")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("RenderMap");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        McpAuthorizationHelper.EnsureScopePermits(httpContext, OperatorOperation.Read);

        var argument = McpToolHelpers.ParseArguments(arguments, MapToolJsonContext.Default.McpRenderMapArgument);

        if (argument.Layers is not { Count: > 0 })
        {
            throw new GeoprocessingValidationException("'layers' is required and must contain at least one layer.");
        }

        if (argument.Layers.Count > MapToolSchemas.MaxRenderLayers)
        {
            throw new GeoprocessingValidationException(
                $"'layers' exceeds the maximum of {MapToolSchemas.MaxRenderLayers.ToString(CultureInfo.InvariantCulture)}.");
        }

        var layers = DistinctRenderLayers(argument.Layers);

        var bbox = ResolveBbox(argument.Bbox);
        var bboxSrid = argument.BboxSrid ?? 4326;
        if (bboxSrid <= 0)
        {
            throw new GeoprocessingValidationException("'bboxSrid' must be a positive SRID/WKID.");
        }

        var width = ResolveSize(argument.Width, "width");
        var height = ResolveSize(argument.Height, "height");

        var graphProvider = httpContext.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var resolvedState = await ResolveRenderLayersAsync(
            httpContext,
            new LayerResolveRequest { Snapshot = snapshot, Layers = layers, Bbox = bbox, BboxSrid = bboxSrid },
            cancellationToken).ConfigureAwait(false);
        var (storageLayerIds, renderedLayers, resolvedLayers, appliedStyleJson) =
            (resolvedState.StorageLayerIds, resolvedState.RenderedLayers, resolvedState.ResolvedLayers, resolvedState.AppliedStyleJson);
        var (hasRasterCoverage, isRasterLayer, bboxWarnings) =
            (resolvedState.HasRasterCoverage, resolvedState.IsRasterLayer, resolvedState.BboxWarnings);

        var request = new MapRenderRequest
        {
            BoundingBox = bbox,
            Width = width,
            Height = height,
            BoundingBoxCrs = bboxSrid,
            Crs = bboxSrid,
            Format = RasterFormat.PNG,
            Transparent = argument.Transparent ?? false,
            ResolvedLayers = resolvedLayers,
            AppliedStyleJsonByLayerId = appliedStyleJson.Count > 0 ? appliedStyleJson : null
        };

        var renderer = httpContext.RequestServices.GetRequiredService<IRasterMapRenderer>();
        var result = await renderer
            .RenderDatasetMapAsync(storageLayerIds, request, cancellationToken)
            .ConfigureAwait(false);

        if (result.Data.Length == 0)
        {
            // An empty payload here means the layer(s) yielded no pixels — no raster
            // coverage and no renderable vector features in the requested window. A genuine
            // renderer-capability failure (e.g. the native SkiaSharp library missing on a
            // serverless/AOT image) is raised as RasterRenderingUnavailableException before
            // this point and mapped to a failed_precondition capability error, so
            // this message stays specific to the no-data case rather than a generic failure.
            throw new GeoprocessingNotFoundException(
                "Map rendering produced no output: the requested layer(s) have no raster coverage or renderable features within the requested bounding box.");
        }

        RecordRenderProvenance(httpContext, (snapshot, renderedLayers, request, bboxSrid), result.Data);

        var isBlank = PopulateLayerCountsAndBlankState(
            renderedLayers,
            new LayerComposition
            {
                IsRasterLayer = isRasterLayer,
                HasRasterCoverage = result.HasRasterCoverage ?? hasRasterCoverage
            },
            result.LayerFeatureCounts);
        if (isBlank)
        {
            bboxWarnings.Add("The rendered image is blank: no vector features were drawn in the requested bounding box.");
        }

        var warnings = bboxWarnings.Count > 0 ? bboxWarnings : null;
        var renderSummary = new RenderSummary
        {
            Bbox = bbox,
            BboxSrid = bboxSrid,
            IsBlank = isBlank,
            Warnings = warnings
        };
        var warningsNote = warnings is null ? string.Empty : " Warnings: " + string.Join(" ", warnings);

        var extentDescription = string.Format(
            CultureInfo.InvariantCulture,
            "over bbox [{0}, {1}, {2}, {3}] (SRID {4})",
            bbox[0],
            bbox[1],
            bbox[2],
            bbox[3],
            bboxSrid);
        var layerCountDescription = string.Format(
            CultureInfo.InvariantCulture,
            "{0} layer{1}",
            storageLayerIds.Length,
            storageLayerIds.Length == 1 ? string.Empty : "s");

        // The effective per-layer styles are reported on both result shapes so an
        // applied preset (honua_apply_style_preset) stays observable in the caption.
        var styleNote = BuildStyleNote(renderedLayers);

        // Default: hand back a fetchable artifact href instead of inlining a
        // multi-megabyte base64 PNG into the model context. Inline only when the
        // caller opts in via maxInlineBytes (clamped to the server ceiling), the
        // encoded image fits under it, and the serialized result fits the view budget.
        // A retry is suggested only when the JSON-escaped image fits the ceiling.
        var maxInlineBytes = Math.Clamp(argument.MaxInlineBytes ?? 0, 0, MapToolSchemas.MaxInlineBytesCeiling);
        var encodedBytes = Base64EncodedLength(result.Data.Length);
        var base64 = encodedBytes <= MapToolSchemas.MaxInlineBytesCeiling ? Convert.ToBase64String(result.Data) : null;
        var inlinable = base64 is not null && JsonEscapedLength(base64) <= MapToolSchemas.MaxInlineBytesCeiling;
        if (base64 is not null && maxInlineBytes > 0 && encodedBytes <= maxInlineBytes)
        {
            var rendered = new RenderedMap
            {
                Result = result,
                Summary = renderSummary,
                Layers = renderedLayers,
                Caption = InlineCaption(result, layerCountDescription, extentDescription)
                    + (styleNote is null ? string.Empty : " " + styleNote)
                    + warningsNote,
            };
            if (FitInlineResult(rendered, base64) is { } inlineResult)
            {
                return inlineResult;
            }

            inlinable = false;
        }

        var temporaryFileService = httpContext.RequestServices.GetRequiredService<ITemporaryFileService>();
        var href = await temporaryFileService
            .StoreTemporaryFileAsync(
                result.Data,
                result.ContentType,
                TimeSpan.FromHours(1),
                principal: httpContext.User,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var linkedOutput = BuildRenderOutput(
            result,
            renderSummary,
            renderedLayers,
            new McpRenderedImage
            {
                Format = result.ContentType,
                Width = result.Width,
                Height = result.Height,
                ByteLength = result.Data.Length,
                Uri = href,
                Inlined = false
            });
        var (linkedStructuredContent, linkedJsonText) = McpToolHelpers.SerializeStructured(
            linkedOutput,
            MapToolJsonContext.Default.McpRenderMapOutput);

        var caption = string.Format(
            CultureInfo.InvariantCulture,
            "Rendered {0} at {1}x{2} px {3} ({4}, {5:N0} bytes). Fetch the image at {6} (expires in 1h); returned as an artifact reference to conserve context. {7}",
            layerCountDescription,
            result.Width,
            result.Height,
            extentDescription,
            result.ContentType,
            result.Data.Length,
            href,
            inlinable ? InlineRetryHint(encodedBytes) : TooLargeToInlineHint);
        if (styleNote is not null)
        {
            caption = caption + " " + styleNote;
        }

        caption += warningsNote;

        return new McpToolsCallResult
        {
            IsError = false,
            StructuredContent = linkedStructuredContent,
            Content =
            [
                new McpContentBlock { Type = "text", Text = caption },
                new McpContentBlock { Type = "text", Text = linkedJsonText },
                new McpContentBlock
                {
                    Type = "resource_link",
                    Uri = href,
                    Name = "rendered-map",
                    MimeType = result.ContentType
                }
            ]
        };
    }

    private static void RecordRenderProvenance(
        HttpContext httpContext,
        (MetadataV2GraphSnapshot Snapshot, McpRenderedLayer[] RenderedLayers, MapRenderRequest Request, int BboxSrid) render,
        byte[] imageData)
    {
        McpToolProvenanceRecorder.RecordRenderMap(
            httpContext,
            new RenderProvenanceContext
            {
                Snapshot = render.Snapshot,
                RenderedLayers = render.RenderedLayers,
                Bbox = render.Request.BoundingBox,
                BboxSrid = render.BboxSrid,
                Width = render.Request.Width,
                Height = render.Request.Height,
                Transparent = render.Request.Transparent,
            },
            imageData);
    }

    private sealed class LayerResolveRequest
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required List<McpRenderLayerRef> Layers { get; init; }
        public required double[] Bbox { get; init; }
        public required int BboxSrid { get; init; }
    }

    private sealed class ResolvedRenderLayers
    {
        public required int[] StorageLayerIds { get; init; }
        public required McpRenderedLayer[] RenderedLayers { get; init; }
        public required ResolvedMapLayer[] ResolvedLayers { get; init; }
        public required Dictionary<int, string> AppliedStyleJson { get; init; }
        public required bool HasRasterCoverage { get; init; }
        public required bool[] IsRasterLayer { get; init; }
        public required List<string> BboxWarnings { get; init; }
    }

    private sealed class LayerResolveAccumulator
    {
        public required int[] StorageLayerIds { get; init; }
        public required McpRenderedLayer[] RenderedLayers { get; init; }
        public required ResolvedMapLayer[] ResolvedLayers { get; init; }
        public Dictionary<int, string> AppliedStyleJson { get; } = new();
        public required bool[] IsRasterLayer { get; init; }
        public List<string> BboxWarnings { get; } = [];
        public HashSet<string> SeenWarnings { get; } = new(StringComparer.Ordinal);
        public bool HasRasterCoverage { get; set; }
        public bool HasVectorLayer { get; set; }
    }

    private static async Task<ResolvedRenderLayers> ResolveRenderLayersAsync(
        HttpContext httpContext,
        LayerResolveRequest input,
        CancellationToken cancellationToken)
    {
        var styleCatalog = httpContext.RequestServices.GetService<IStyleCatalog>();
        var count = input.Layers.Count;
        var state = new LayerResolveAccumulator
        {
            StorageLayerIds = new int[count],
            RenderedLayers = new McpRenderedLayer[count],
            ResolvedLayers = new ResolvedMapLayer[count],
            IsRasterLayer = new bool[count]
        };
        for (var i = 0; i < count; i++)
        {
            await ResolveSingleLayerAsync(httpContext, (input, styleCatalog, state, i), cancellationToken)
                .ConfigureAwait(false);
        }

        return new ResolvedRenderLayers
        {
            StorageLayerIds = state.StorageLayerIds,
            RenderedLayers = state.RenderedLayers,
            ResolvedLayers = state.ResolvedLayers,
            AppliedStyleJson = state.AppliedStyleJson,
            HasRasterCoverage = state.HasRasterCoverage,
            IsRasterLayer = state.IsRasterLayer,
            BboxWarnings = state.BboxWarnings
        };
    }

    private static async Task ResolveSingleLayerAsync(
        HttpContext httpContext,
        (LayerResolveRequest Input, IStyleCatalog? StyleCatalog, LayerResolveAccumulator State, int Index) ctx,
        CancellationToken cancellationToken)
    {
        var (input, state, i) = (ctx.Input, ctx.State, ctx.Index);
        var layerRef = input.Layers[i];
        var resolved = await MapToolLayerResolver.ResolveForReadAsync(
            httpContext, input.Snapshot, layerRef.ServiceId, layerRef.ServiceLayerIndex, AuthorizationOperation.Query, cancellationToken)
            .ConfigureAwait(false);
        EnsureDistinctStorageIdentity(state.ResolvedLayers, i, resolved);
        state.StorageLayerIds[i] = resolved.StorageLayerId;
        state.ResolvedLayers[i] = new ResolvedMapLayer(resolved.StorageLayerId, resolved.Resource.Metadata.Id)
        {
            Source = new MetadataV2ServiceLayerTriple(resolved.Service, resolved.Publication, resolved.Resource)
            {
                StorageLayerId = resolved.StorageLayerId,
                Snapshot = input.Snapshot
            }
        };
        RecordLayerKind(state, i, resolved.Resource);
        AddDistinctWarnings(state.BboxWarnings, state.SeenWarnings, McpBboxCrsWarnings.Build(input.Bbox, input.BboxSrid, resolved.Resource));
        await RecordLayerStyleAsync(httpContext, (ctx.StyleCatalog, state, i, resolved, layerRef.ServiceLayerIndex!.Value), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task RecordLayerStyleAsync(
        HttpContext httpContext,
        (IStyleCatalog? StyleCatalog, LayerResolveAccumulator State, int Index, MapToolLayerContext Resolved, int LayerIndex) ctx,
        CancellationToken cancellationToken)
    {
        var appliedStyle = await ResolveVisibleAppliedStyleAsync(
            httpContext,
            new AppliedStyleRequest(ctx.StyleCatalog, ctx.Resolved.StorageLayerId, ctx.Resolved.Resource),
            cancellationToken).ConfigureAwait(false);
        if (appliedStyle is not null)
        {
            ctx.State.AppliedStyleJson[ctx.Resolved.StorageLayerId] = appliedStyle.MapLibreStyleJson ?? string.Empty;
        }

        var (styleRendering, unsupported) = ClassifyStyleRendering(ctx.Resolved.Resource, appliedStyle);
        ctx.State.RenderedLayers[ctx.Index] = new McpRenderedLayer
        {
            ServiceId = ctx.Resolved.Service.Metadata.Id,
            ServiceLayerIndex = ctx.LayerIndex,
            StyleId = appliedStyle?.StyleId,
            StyleRendering = styleRendering,
            UnsupportedStyleConstructs = unsupported
        };
    }

    private static void RecordLayerKind(LayerResolveAccumulator state, int index, MetadataV2Object resource)
    {
        state.IsRasterLayer[index] = IsRasterCoverage(resource);
        if (!state.IsRasterLayer[index])
        {
            state.HasVectorLayer = true;
            return;
        }

        if (state.HasVectorLayer)
        {
            throw new GeoprocessingValidationException(
                "'layers' places a raster coverage layer above a vector feature layer. "
                + "Order raster coverage layers first (beneath vector feature layers) to composite them in one image.");
        }

        state.HasRasterCoverage = true;
    }

    private sealed class RenderSummary
    {
        public required IReadOnlyList<double> Bbox { get; init; }
        public required int BboxSrid { get; init; }
        public required bool IsBlank { get; init; }
        public IReadOnlyList<string>? Warnings { get; init; }
    }

    private static void AddDistinctWarnings(List<string> target, HashSet<string> seen, IEnumerable<string> warnings)
    {
        foreach (var warning in warnings)
        {
            if (seen.Add(warning))
            {
                target.Add(warning);
            }
        }
    }

    private sealed class LayerComposition
    {
        public required bool[] IsRasterLayer { get; init; }
        public required bool HasRasterCoverage { get; init; }
    }

    private static bool PopulateLayerCountsAndBlankState(
        McpRenderedLayer[] renderedLayers,
        LayerComposition composition,
        IReadOnlyList<int>? vectorCounts)
    {
        if (vectorCounts is null)
        {
            return false;
        }

        var vectorIndex = 0;
        var anyVectorFeature = false;
        for (var i = 0; i < renderedLayers.Length; i++)
        {
            if (composition.IsRasterLayer[i])
            {
                continue;
            }

            if (vectorIndex < vectorCounts.Count)
            {
                var count = vectorCounts[vectorIndex];
                renderedLayers[i].FeatureCount = count;
                anyVectorFeature |= count > 0;
                vectorIndex++;
            }
        }

        return !composition.HasRasterCoverage && !anyVectorFeature;
    }

    private static McpRenderMapOutput BuildRenderOutput(
        RasterResult result,
        RenderSummary summary,
        IReadOnlyList<McpRenderedLayer> layers,
        McpRenderedImage image) => new()
        {
            Format = result.ContentType,
            Width = result.Width,
            Height = result.Height,
            ByteLength = result.Data.Length,
            Bbox = summary.Bbox,
            BboxSrid = summary.BboxSrid,
            IsBlank = summary.IsBlank,
            Warnings = summary.Warnings,
            Layers = layers,
            Image = image
        };

    private static double[] ResolveBbox(IReadOnlyList<double>? bbox)
    {
        if (bbox is null || bbox.Count != 4)
        {
            throw new GeoprocessingValidationException("'bbox' must contain exactly four numbers: [minX, minY, maxX, maxY].");
        }

        var minX = bbox[0];
        var minY = bbox[1];
        var maxX = bbox[2];
        var maxY = bbox[3];
        if (maxX <= minX || maxY <= minY)
        {
            throw new GeoprocessingValidationException("'bbox' max ordinates must be greater than the min ordinates.");
        }

        return [minX, minY, maxX, maxY];
    }

    private sealed record AppliedStyleRequest(
        IStyleCatalog? StyleCatalog,
        int StorageLayerId,
        MetadataV2Object Resource);

    private static async Task<StyleCatalogRecord?> ResolveVisibleAppliedStyleAsync(
        HttpContext httpContext,
        AppliedStyleRequest request,
        CancellationToken cancellationToken)
    {
        if (request.StyleCatalog is null)
        {
            return null;
        }

        var styles = await request.StyleCatalog
            .GetStylesForLayerAsync(request.StorageLayerId, cancellationToken)
            .ConfigureAwait(false);
        if (styles.Count == 0)
        {
            return null;
        }

        // Ordinal 0 (first) is the primary/default style by convention.
        var applied = styles[0];
        var withheld = await StyleDocumentWithheldFields
            .ResolveAsync(httpContext, request.Resource, cancellationToken)
            .ConfigureAwait(false);
        if (withheld.Count == 0)
        {
            return applied;
        }

        var filteredJson = StyleDocumentWithheldFields.WithoutWithheldMapLibre(
            applied.MapLibreStyleJson ?? string.Empty, withheld)
            ?? StyleDocumentWithheldFields.EmptyMapLibreStyle;
        return applied with { MapLibreStyleJson = filteredJson };
    }

    private static (string StyleRendering, IReadOnlyList<string>? Unsupported) ClassifyStyleRendering(
        MetadataV2Object resource,
        StyleCatalogRecord? appliedStyle)
    {
        if (appliedStyle is null)
        {
            return (AppliedStyleRenderSupport.Default, null);
        }

        var geometryType = resource.ReadGeometryType();
        if (IsRasterCoverage(resource))
        {
            // A raster coverage renders its native pixels; a vector style bound to it is not drawn.
            return (AppliedStyleRenderSupport.UnsupportedStyleConstruct,
                ["the applied vector style is not drawn on a raster coverage layer (coverage pixels render natively)"]);
        }

        var unsupported = AppliedStyleRenderSupport.FindUnsupportedConstructs(appliedStyle.MapLibreStyleJson, geometryType);
        return unsupported.Count == 0
            ? (AppliedStyleRenderSupport.Applied, null)
            : (AppliedStyleRenderSupport.UnsupportedStyleConstruct, unsupported);
    }

    // Mirrors the vector-aware renderer's geometry test: a resource without a geometry
    // type or geometry field renders from raster coverage pixels.
    private static bool IsRasterCoverage(MetadataV2Object resource)
        => resource.ReadGeometryType() == MetadataV2GeometryType.None && resource.FindPrimaryGeometryField() is null;

    private static List<McpRenderLayerRef> DistinctRenderLayers(IReadOnlyList<McpRenderLayerRef> requested)
    {
        var distinct = new List<McpRenderLayerRef>(requested.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in requested)
        {
            if (layer is null)
            {
                throw new GeoprocessingValidationException("'layers' entries must be non-null objects.");
            }

            if (string.IsNullOrWhiteSpace(layer.ServiceId) || layer.ServiceLayerIndex is null)
            {
                distinct.Add(layer);
                continue;
            }

            if (seen.Add(layer.ServiceId.Trim() + "\n" + layer.ServiceLayerIndex.Value.ToString(CultureInfo.InvariantCulture)))
            {
                distinct.Add(layer);
            }
        }

        return distinct;
    }

    // The renderer resolves each layer's resource by storage layer id, so two requested
    // layers sharing a storage layer id but bound to different Metadata v2 resources
    // would both render with the first resource's identity.
    private static void EnsureDistinctStorageIdentity(
        ResolvedMapLayer[] resolvedSoFar,
        int count,
        MapToolLayerContext resolved)
    {
        for (var i = 0; i < count; i++)
        {
            var earlier = resolvedSoFar[i];
            if (earlier.LayerId == resolved.StorageLayerId &&
                !string.Equals(earlier.ResourceId, resolved.Resource.Metadata.Id, StringComparison.Ordinal))
            {
                throw new GeoprocessingValidationException(
                    $"'layers' entries {i} and {count} resolve to the same storage layer ({resolved.StorageLayerId.ToString(CultureInfo.InvariantCulture)}) "
                    + "through different published resources, which cannot be rendered with distinct identities in one image. "
                    + "Render them in separate honua_render_map calls.");
            }
        }
    }

    private static string? BuildStyleNote(McpRenderedLayer[] layers)
    {
        if (layers.Length == 0 || Array.TrueForAll(layers, layer => layer.StyleId is null))
        {
            return null;
        }

        var builder = new StringBuilder("Layer styles: ");
        for (var i = 0; i < layers.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            var layer = layers[i];
            builder.Append(layer.StyleId ?? "(default)");
            if (string.Equals(layer.StyleRendering, AppliedStyleRenderSupport.UnsupportedStyleConstruct, StringComparison.Ordinal))
            {
                builder.Append(" [unsupported-style-construct: ");
                builder.AppendJoin("; ", layer.UnsupportedStyleConstructs ?? []);
                builder.Append(']');
            }
        }

        builder.Append('.');
        return builder.ToString();
    }

    private static int ResolveSize(int? requested, string field)
    {
        var size = requested ?? MapToolSchemas.DefaultRenderSize;
        if (size < 1)
        {
            throw new GeoprocessingValidationException($"'{field}' must be a positive integer.");
        }

        return Math.Min(size, MapToolSchemas.MaxRenderSize);
    }

    private sealed class RenderedMap
    {
        public required RasterResult Result { get; init; }
        public required RenderSummary Summary { get; init; }
        public required McpRenderedLayer[] Layers { get; init; }
        public required string Caption { get; init; }
    }

    private static string InlineCaption(RasterResult result, string layerCountDescription, string extentDescription)
        => string.Format(
            CultureInfo.InvariantCulture,
            "Rendered {0} at {1}x{2} px {3} ({4}, {5:N0} bytes, inlined).",
            layerCountDescription,
            result.Width,
            result.Height,
            extentDescription,
            result.ContentType,
            result.Data.Length);

    // Carry the base64 payload once in the MCP image content block rather than duplicating it
    // across structuredContent and the JSON text mirror; null when the result would not fit the budget.
    private static McpToolsCallResult? FitInlineResult(RenderedMap rendered, string base64)
    {
        var result = rendered.Result;
        var output = BuildRenderOutput(
            result,
            rendered.Summary,
            rendered.Layers,
            new McpRenderedImage
            {
                Format = result.ContentType,
                Width = result.Width,
                Height = result.Height,
                ByteLength = result.Data.Length,
                Inlined = true
            });
        var (structuredContent, inlineJsonText) = McpToolHelpers.SerializeStructured(
            output,
            MapToolJsonContext.Default.McpRenderMapOutput);
        var inlineResult = new McpToolsCallResult
        {
            IsError = false,
            StructuredContent = structuredContent,
            Content =
            [
                new McpContentBlock { Type = "text", Text = rendered.Caption },
                new McpContentBlock { Type = "text", Text = inlineJsonText },
                new McpContentBlock { Type = "image", Data = base64, MimeType = result.ContentType }
            ]
        };
        return McpToolHelpers.SerializedResultBytes(inlineResult) <= McpToolHelpers.MaxToolResultBytes ? inlineResult : null;
    }

    private static long Base64EncodedLength(int rawBytes) => 4L * ((rawBytes + 2L) / 3);

    // The default JSON encoder writes '+' as the six-character escape \u002B.
    private static long JsonEscapedLength(string base64) => base64.Length + (5L * base64.Count(character => character == '+'));

    private const string TooLargeToInlineHint = "It is too large to inline; fetch it from the href.";

    private static string InlineRetryHint(long encodedBytes)
        => string.Format(CultureInfo.InvariantCulture, "Pass maxInlineBytes >= {0} to inline it instead.", encodedBytes);
}
