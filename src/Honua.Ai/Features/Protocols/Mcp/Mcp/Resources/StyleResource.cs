// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Rendering;

namespace Honua.Ai.Protocols.Mcp.Resources;

// The stylesheet bodies honua_get_style advertises by reference, under that tool's own access checks.
internal sealed class StyleResource : IMcpResource
{
    public const string Template = McpResourceUris.StylesPrefix + "{styleId}";

    private static readonly (OgcStyleEncoding Encoding, string WireName)[] _encodings =
    [
        (OgcStyleEncoding.GlStyle, "mapbox-style"),
        (OgcStyleEncoding.GeoServicesDrawingInfo, "esri-drawing-info"),
        (OgcStyleEncoding.Sld10, "sld-1.0.0"),
        (OgcStyleEncoding.Sld11, "sld-1.1.0"),
    ];

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<StyleResource> _logger;

    public StyleResource(IGeoprocessingJobService jobService, ILogger<StyleResource> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Family => McpTelemetry.ResourceFamily.Styles;

    public IReadOnlyList<McpResourceDescriptor> Describe() => [];

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() =>
    [
        new McpResourceTemplateDescriptor
        {
            UriTemplate = Template,
            Name = "Style",
            Description = "One style with each stylesheet encoding inline, as listed by honua_get_style.",
            MimeType = McpResourceHelpers.JsonMimeType
        }
    ];

    public bool CanHandle(string uri) => McpResourceUris.StyleIdCandidates(uri).Length > 0;

    public async Task<McpResourcesReadResult> ReadAsync(HttpContext httpContext, string uri, CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetStyle");
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService.EnsureCallerAuthorizedAsync(
                principal, OperatorResourceType.PublishedService, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var projection = httpContext.RequestServices.GetService<IOgcStyleProjection>()
            ?? throw new GeoprocessingStoreUnavailableException("The style catalog is not available on this server.");
        McpLog.ResourceRead(_logger, Family, uri);
        var style = await FindReadableStyleAsync(httpContext, projection, McpResourceUris.StyleIdCandidates(uri)).ConfigureAwait(false)
            ?? throw new GeoprocessingNotFoundException($"No style was found at '{uri}'.");
        var output = new McpGetStyleOutput
        {
            StyleId = style.StyleId,
            Title = style.Title,
            Description = style.Description,
            StyleVersion = style.VersionNumber(),
            Encodings = await ReadEncodingsAsync(httpContext, projection, style.StyleId).ConfigureAwait(false),
        };
        return McpResourceHelpers.SingleJsonContent(uri, output, MapToolJsonContext.Default.McpGetStyleOutput);
    }

    private static async Task<OgcStyleMetadata?> FindReadableStyleAsync(
        HttpContext httpContext, IOgcStyleProjection projection, string[] styleIds)
    {
        foreach (var styleId in styleIds)
        {
            if (await StyledLayerAccess.CanReadAsync(httpContext, styleId, httpContext.RequestAborted).ConfigureAwait(false)
                && await projection.GetStyleMetadataAsync(styleId, httpContext.RequestAborted).ConfigureAwait(false) is { } style)
            {
                return style;
            }
        }

        return null;
    }

    private static async Task<IReadOnlyList<McpStyleEncodingRef>> ReadEncodingsAsync(
        HttpContext httpContext, IOgcStyleProjection projection, string styleId)
    {
        var encodings = new List<McpStyleEncodingRef>(_encodings.Length);
        foreach (var (encoding, wireName) in _encodings)
        {
            var sheet = await projection.GetPublishedStylesheetAsync(styleId, encoding, httpContext.RequestAborted)
                .ConfigureAwait(false);
            if (sheet is not null)
            {
                encodings.Add(new McpStyleEncodingRef
                {
                    Encoding = wireName,
                    MediaType = sheet.MediaType,
                    InlineBody = await StyleDocumentWithheldFields
                        .WithoutWithheldStylesheetAsync(httpContext, styleId, sheet).ConfigureAwait(false),
                });
            }
        }

        return encodings;
    }
}
