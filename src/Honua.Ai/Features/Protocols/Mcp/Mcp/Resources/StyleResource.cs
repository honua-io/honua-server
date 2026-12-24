// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Rendering;

namespace Honua.Ai.Protocols.Mcp.Resources;

// The stylesheet bodies honua_get_style advertises by reference, under that tool's own access checks.
internal sealed class StyleResource : IMcpResource
{
    public const string Template = McpResourceUris.StylesPrefix + "{styleId}";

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

    public bool CanHandle(string uri) => McpResourceUris.StyleIdFrom(uri) is not null;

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
        var style = McpResourceUris.StyleIdFrom(uri) is { } styleId
            && await StyledLayerAccess.CanReadAsync(httpContext, styleId, cancellationToken).ConfigureAwait(false)
                ? await projection.GetStyleMetadataAsync(styleId, cancellationToken).ConfigureAwait(false)
                : null;
        if (style is null)
        {
            throw new GeoprocessingNotFoundException($"No style was found at '{uri}'.");
        }

        var output = new McpGetStyleOutput
        {
            StyleId = style.StyleId,
            Title = style.Title,
            Description = style.Description,
            StyleVersion = style.VersionNumber(),
            Encodings = await ReadEncodingsAsync(httpContext, style.StyleId, cancellationToken).ConfigureAwait(false),
        };
        return McpResourceHelpers.SingleJsonContent(uri, output, MapToolJsonContext.Default.McpGetStyleOutput);
    }

    private static async Task<IReadOnlyList<McpStyleEncodingRef>> ReadEncodingsAsync(
        HttpContext httpContext, string styleId, CancellationToken cancellationToken)
    {
        var projection = httpContext.RequestServices.GetRequiredService<IOgcStyleProjection>();
        var encodings = new List<McpStyleEncodingRef>();
        foreach (var (encoding, wireName, _) in GetStyleTool.SupportedEncodings)
        {
            var sheet = await projection.GetPublishedStylesheetAsync(styleId, encoding, cancellationToken).ConfigureAwait(false);
            if (sheet is null)
            {
                continue;
            }

            var visible = await StyleDocumentWithheldFields.WithoutWithheldStylesheetAsync(httpContext, styleId, sheet)
                .ConfigureAwait(false);
            encodings.Add(new McpStyleEncodingRef
            {
                Encoding = wireName,
                MediaType = sheet.MediaType,
                InlineBody = encoding == OgcStyleEncoding.GlStyle ? StyleGlyphs.EnsureReferenced(visible.Content) : visible.Content,
            });
        }

        return encodings;
    }
}
