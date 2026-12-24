// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Rendering;

namespace Honua.Ai.Protocols.Mcp.MapTools;

internal sealed class GetStyleTool : IMcpTool
{
    public const string ToolName = "honua_get_style";

    private const string ToolDescription =
        "Inspect a layer's or a catalog style's stylesheet/renderer (read-only) via the OGC API - Styles surface. "
        + "Resolve a single style by 'styleId', or resolve a published layer's primary/default style by 'serviceId'+'serviceLayerIndex'; "
        + "omit all three to list the available styles (a discovery catalog of styleId/title). "
        + "A resolved style advertises its encodings — MapLibre style JSON ('mapbox-style', the canonical form), Esri 'esri-drawing-info' (drawingInfo renderer), and SLD 'sld-1.0.0'/'sld-1.1.0' — each by reference; "
        + "set includeStylesheet=true (with 'encoding', default 'mapbox-style') to inline the selected stylesheet body. "
        + "Use the returned styleId as a preset for honua_apply_style_preset to make a layer render in that style. "
        + "Part of the styled-map arc: query/analyze -> honua_publish_result -> honua_apply_style_preset -> honua_render_map.";

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<GetStyleTool> _logger;

    public GetStyleTool(IGeoprocessingJobService jobService, ILogger<GetStyleTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Get style",
        Description = ToolDescription,
        InputSchema = MapToolSchemas.GetStyleArgumentSchema,
        OutputSchema = McpToolOutputSchemas.GetStyleOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Get style")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetStyle");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        // Reading style/presentation metadata for a published service is gated on
        // the same operator-read grant the honua://published-services resource
        // enforces, so a query-capable principal can inspect styles.
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.PublishedService, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var argument = McpToolHelpers.ParseArguments(arguments, MapToolJsonContext.Default.McpGetStyleArgument);

        // The same style catalog OGC API - Styles and the Console Styles page read.
        var projection = httpContext.RequestServices.GetService<IOgcStyleProjection>()
            ?? throw new GeoprocessingStoreUnavailableException("The style catalog is not available on this server.");

        // List mode: no styleId and no layer address -> discovery catalog.
        var hasStyleId = !string.IsNullOrWhiteSpace(argument.StyleId);
        var hasLayer = !string.IsNullOrWhiteSpace(argument.ServiceId) || argument.ServiceLayerIndex is not null;
        if (!hasStyleId && !hasLayer)
        {
            var styles = await StyledLayerAccess.ReadableAsync(
                httpContext, await projection.ListStylesAsync(cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false);
            return McpToolHelpers.SuccessResult(
                BuildListOutput(styles),
                MapToolJsonContext.Default.McpGetStyleOutput,
                SummarizeStyleOutput);
        }

        var (styleId, targetResource) = hasStyleId
            ? (argument.StyleId!.Trim(), (MetadataV2Object?)null)
            : await ResolveLayerStyleAsync(httpContext, argument, cancellationToken).ConfigureAwait(false);

        var style = await StyledLayerAccess.CanReadAsync(httpContext, styleId, cancellationToken).ConfigureAwait(false)
            ? await projection.GetStyleMetadataAsync(styleId, cancellationToken).ConfigureAwait(false)
            : null;
        if (style is null)
        {
            throw new GeoprocessingNotFoundException($"Style '{styleId}' was not found in the style catalog.");
        }

        var encoding = ParseEncoding(argument.Encoding);
        var inlineBody = argument.IncludeStylesheet ?? false
            ? await ResolveVisibleStylesheetAsync(httpContext, (style.StyleId, targetResource), encoding).ConfigureAwait(false)
            : null;
        return McpToolHelpers.SuccessResult(
            BuildStyleOutput(style, encoding, inlineBody),
            MapToolJsonContext.Default.McpGetStyleOutput,
            SummarizeStyleOutput);
    }

    private static string SummarizeStyleOutput(McpGetStyleOutput output)
    {
        if (output.Styles is { } styles)
        {
            return string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "Listed {0} style(s) in the catalog. Full styleId/title/uri entries in structuredContent.styles; "
                + "pass a styleId to honua_apply_style_preset to style a layer.",
                styles.Count);
        }

        var inlined = output.Encodings?.FirstOrDefault(e => e.InlineBody is not null);
        var encodingNote = inlined is null
            ? "encodings advertised by reference"
            : string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "'{0}' stylesheet inlined ({1:N0} chars)",
                inlined.Encoding,
                inlined.InlineBody!.Length);

        return string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "Resolved style '{0}' ({1}, v{2}; {3}). Full projection in structuredContent; "
            + "apply it to a layer with honua_apply_style_preset.",
            output.StyleId,
            output.Title ?? "untitled",
            output.StyleVersion ?? 0,
            encodingNote);
    }

    // A style bound through the catalog wins; otherwise the layer presents its own collection style.
    private static async Task<(string StyleId, MetadataV2Object? Resource)> ResolveLayerStyleAsync(
        HttpContext httpContext,
        McpGetStyleArgument argument,
        CancellationToken cancellationToken)
    {
        var graphProvider = httpContext.RequestServices.GetService<IMetadataV2GraphProvider>()
            ?? throw new GeoprocessingStoreUnavailableException("The metadata catalog is not available on this server.");
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var layer = await MapToolLayerResolver.ResolveForReadAsync(
            httpContext, snapshot, argument.ServiceId, argument.ServiceLayerIndex, AuthorizationOperation.Metadata, cancellationToken)
            .ConfigureAwait(false);

        var bound = httpContext.RequestServices.GetService<IStyleCatalog>() is { } styleCatalog
            ? await styleCatalog.GetStylesForLayerAsync(layer.StorageLayerId, cancellationToken).ConfigureAwait(false)
            : [];
        if (bound.Count > 0)
        {
            return (bound[0].StyleId, layer.Resource);
        }

        var layerStyleId = LayerStyleIds.Of(layer.Resource);
        return !string.IsNullOrWhiteSpace(layerStyleId)
            ? (layerStyleId, layer.Resource)
            : throw new GeoprocessingNotFoundException(
                $"Layer {argument.ServiceLayerIndex} on service '{argument.ServiceId}' has no style bound. "
                + "Apply one with honua_apply_style_preset.");
    }

    // The stylesheet without rules, layers or classes that read a field withheld from this caller.
    private static async Task<string?> ResolveVisibleStylesheetAsync(
        HttpContext httpContext, (string StyleId, MetadataV2Object? Resource) target, OgcStyleEncoding encoding)
    {
        var projection = httpContext.RequestServices.GetRequiredService<IOgcStyleProjection>();
        var sheet = await projection.GetPublishedStylesheetAsync(target.StyleId, encoding, httpContext.RequestAborted).ConfigureAwait(false);
        if (sheet is null)
        {
            return null;
        }

        var visible = target.Resource is not null
            ? await StyleDocumentWithheldFields.WithoutWithheldStylesheetAsync(httpContext, target.Resource, sheet).ConfigureAwait(false)
            : await StyleDocumentWithheldFields.WithoutWithheldStylesheetAsync(httpContext, target.StyleId, sheet).ConfigureAwait(false);
        return visible.Content;
    }

    private static McpGetStyleOutput BuildStyleOutput(OgcStyleMetadata style, OgcStyleEncoding selected, string? selectedBody)
        => new()
        {
            StyleId = style.StyleId,
            Title = style.Title,
            Description = style.Description,
            StyleVersion = style.VersionNumber(),
            Encodings = SupportedEncodings.Select(supported =>
            {
                var inlineBody = supported.Encoding == selected ? selectedBody : null;
                if (inlineBody is not null && selected == OgcStyleEncoding.GlStyle)
                {
                    inlineBody = StyleGlyphs.EnsureReferenced(inlineBody);
                }

                return new McpStyleEncodingRef
                {
                    Encoding = supported.Wire,
                    MediaType = supported.MediaType,
                    InlineBody = inlineBody,
                    StorageRef = inlineBody is null ? McpResourceUris.StyleUri(style.StyleId) : null
                };
            }).ToArray()
        };

    private static McpGetStyleOutput BuildListOutput(IReadOnlyList<OgcStyleSummary> styles)
        => new()
        {
            Styles = styles.Select(style => new McpStyleSummary
            {
                StyleId = style.StyleId,
                Title = style.Title,
                Uri = McpResourceUris.StyleUri(style.StyleId)
            }).ToArray()
        };

    private static OgcStyleEncoding ParseEncoding(string? encoding)
    {
        if (string.IsNullOrWhiteSpace(encoding))
        {
            return OgcStyleEncoding.GlStyle;
        }

        return encoding.Trim().ToLowerInvariant() switch
        {
            "mapbox-style" => OgcStyleEncoding.GlStyle,
            "sld-1.0.0" => OgcStyleEncoding.Sld10,
            "sld-1.1.0" => OgcStyleEncoding.Sld11,
            "esri-drawing-info" => OgcStyleEncoding.GeoServicesDrawingInfo,
            _ => throw new GeoprocessingValidationException(
                $"Unsupported style encoding '{encoding}'. Supported encodings: "
                + "mapbox-style, sld-1.0.0, sld-1.1.0, esri-drawing-info.")
        };
    }

    // The encodings the OGC API - Styles surface can produce for a catalog style,
    // in advertise order: canonical MapLibre first, then the derived encodings.
    internal static readonly (OgcStyleEncoding Encoding, string Wire, string MediaType)[] SupportedEncodings =
    [
        (OgcStyleEncoding.GlStyle, "mapbox-style", "application/vnd.mapbox.style+json"),
        (OgcStyleEncoding.GeoServicesDrawingInfo, "esri-drawing-info", "application/vnd.esri.drawinginfo+json"),
        (OgcStyleEncoding.Sld10, "sld-1.0.0", "application/vnd.ogc.sld+xml;version=1.0"),
        (OgcStyleEncoding.Sld11, "sld-1.1.0", "application/vnd.ogc.sld+xml;version=1.1"),
    ];
}
