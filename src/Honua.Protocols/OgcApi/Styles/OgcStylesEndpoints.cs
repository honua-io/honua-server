// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Styles.Handlers;
using Honua.Protocols.Ogc.Api.Styles.Models;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Protocols.Ogc.Api.Styles;

public static partial class OgcStylesEndpoints
{
    private const string SldBaseMediaType = "application/vnd.ogc.sld+xml";

    private static readonly ImmutableHashSet<string> MetadataQueryParameters =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "f");

    private static readonly ImmutableHashSet<string> StylesheetQueryParameters =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "f", "stored");

    private static readonly ImmutableHashSet<string> OpenApiQueryParameters =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "f");

    public static void MapOgcStylesEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/ogc/styles")
            .WithTags("OGC API - Styles");

        group.MapGet(string.Empty, GetStyles)
            .WithDisplayName("Styles List")
            .WithName("GetStylesList")
            .WithSummary("Get the OGC API - Styles landing/styles list")
            .WithDescription("Returns the landing-page links and the list of styles available on the server")
            .Produces<StylesList>(StatusCodes.Status200OK, MediaTypes.Json)
            .CacheOutput("OgcStylesList");

        group.MapGet("/conformance", GetConformance)
            .WithDisplayName("Styles API Conformance")
            .WithName("GetStylesConformance")
            .WithSummary("Get OGC API - Styles conformance classes")
            .WithDescription("Returns the conformance classes that the server implements from OGC API - Styles")
            .Produces<OgcStylesConformance>()
            .CacheOutput("OgcStylesConformance");

        group.MapGet("/openapi.json", GetOpenApiSpec)
            .WithDisplayName("Styles API OpenAPI Specification")
            .WithName("GetStylesOpenApiSpec")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API - Styles")
            .WithDescription("The OpenAPI specification describes all available OGC API - Styles endpoints")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .Produces<object>(StatusCodes.Status200OK, MediaTypes.OpenApi)
            .Produces(StatusCodes.Status404NotFound)
            .CacheOutput("OgcStylesOpenApi");

        group.MapGet("/{styleId}", GetStylesheet)
            .WithDisplayName("Get Stylesheet")
            .WithName("GetStylesheet")
            .WithSummary("Get a stylesheet")
            .WithDescription("Returns the stylesheet for a style. The encoding is selected by the f query parameter or the Accept header: MapLibre JSON (default), derived SLD 1.0/1.1, or derived Esri drawingInfo.")
            .Produces<object>(StatusCodes.Status200OK, MediaTypes.GlStyle)
            .Produces(StatusCodes.Status200OK, contentType: MediaTypes.Sld10)
            .Produces(StatusCodes.Status200OK, contentType: MediaTypes.Sld11)
            .Produces(StatusCodes.Status200OK, contentType: MediaTypes.GeoServicesDrawingInfo)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status406NotAcceptable)
            .CacheOutput("OgcStylesStylesheet");

        MapSharedStyleImpact(group);

        group.MapGet("/{styleId}/metadata", GetStyleMetadata)
            .WithDisplayName("Get Style Metadata")
            .WithName("GetStyleMetadata")
            .WithSummary("Get style metadata")
            .WithDescription("Returns descriptive metadata for a style, including stylesheet, schema (describedby), and preview links")
            .Produces<StyleMetadataResponse>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status404NotFound)
            .CacheOutput("OgcStylesMetadata");

        group.MapPut("/{styleId}", UpdateStyle)
            .WithDisplayName("Update Style")
            .WithName("UpdateStyle")
            .WithSummary("Update an existing style (manage-styles)")
            .WithDescription("Validates and stores a MapLibre stylesheet (or an Esri drawingInfo renderer, converted server-side) for an existing style, whether it is a collection-keyed style or a standalone catalog style. Honors Prefer: handling=strict and ?validate. Use POST to create a standalone style.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status412PreconditionFailed)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status415UnsupportedMediaType)
            .RequireAdminAuthorization();

        group.MapPost(string.Empty, CreateStyle)
            .WithDisplayName("Create Style")
            .WithName("CreateStyle")
            .WithSummary("Create a standalone style (manage-styles)")
            .WithDescription("Validates and stores a MapLibre stylesheet as a new standalone style in the independent style catalog (ADR-0048 Phase 2). The new style's stable identifier is returned in the Location header. Honors Prefer: handling=strict and ?validate.")
            .Produces<StyleEntry>(StatusCodes.Status201Created, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status415UnsupportedMediaType)
            .RequireAdminAuthorization();

        group.MapDelete("/{styleId}", DeleteStyle)
            .WithDisplayName("Delete Style")
            .WithName("DeleteStyle")
            .WithSummary("Delete a style (manage-styles)")
            .WithDescription("Deletes a standalone style from the independent style catalog (ADR-0048 Phase 2).")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .RequireAdminAuthorization();
    }

    private static async Task<IResult> GetStyles(
        HttpContext context,
        string? f,
        IOgcStyleProjection projection,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context,
                f,
                MetadataQueryParameters,
                out var outputFormat,
                out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var basePath = $"{baseUrl}/ogc/styles";

        var summaries = await projection.ListStylesAsync(cancellationToken).ConfigureAwait(false);
        var logger = loggerFactory.CreateLogger("Honua.Protocols.Ogc.Api.Styles.OgcStylesEndpoints");
        OgcStylesLog.StylesListed(logger, summaries.Count);

        var entries = ImmutableArray.CreateBuilder<StyleEntry>(summaries.Count);
        foreach (var summary in summaries)
        {
            if (!await IsStyleVisibleAsync(context, summary.StyleId, graphProvider, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            entries.Add(new StyleEntry
            {
                Id = summary.StyleId,
                Title = summary.Title,
                Links = BuildStylesheetLinks(baseUrl, summary.StyleId)
            });
        }

        var listLinks = OgcCoreMetadataUtilities.BuildLandingPageLinks(context, basePath, outputFormat);
        listLinks.Add(Link.Create(
            href: $"{baseUrl}/ogc/styles/conformance",
            rel: RelationTypes.Conformance,
            type: MediaTypes.Json,
            title: "Conformance declaration"));
        listLinks.Add(Link.Create(
            href: $"{baseUrl}/ogc/styles/openapi.json",
            rel: RelationTypes.ServiceDesc,
            type: MediaTypes.OpenApi,
            title: "API definition"));

        var stylesList = new StylesList
        {
            Styles = entries.ToImmutable(),
            Links = listLinks.ToImmutable()
        };

        return OgcCommonUtilities.FormatMetadataResponse(
            stylesList,
            OgcStylesJsonContext.Default.StylesList,
            outputFormat,
            "Styles");
    }

    private static async Task<IResult> GetConformance(
        HttpContext context,
        string? f,
        OgcStylesConformanceHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context,
                f,
                MetadataQueryParameters,
                out var outputFormat,
                out var errorResult))
        {
            return errorResult!;
        }

        var result = await handler.GetConformanceAsync(cancellationToken).ConfigureAwait(false);
        return OgcCommonUtilities.FormatMetadataResponse(
            result,
            OgcStylesJsonContext.Default.OgcStylesConformance,
            outputFormat,
            "Conformance");
    }

    private static async Task<IResult> GetOpenApiSpec(
        HttpContext context,
        string? f,
        IWebHostEnvironment environment)
    {
        const string fallbackSpec = """
        {
          "openapi": "3.0.3",
          "info": {
            "title": "Honua OGC API Styles",
            "description": "OGC API Styles adapter over Honua per-layer style storage (ADR-0048, Phase 1)",
            "version": "1.0.0"
          },
          "paths": {}
        }
        """;

        return await OgcCoreMetadataUtilities.GetOpenApiSpecAsync(
            context,
            f,
            environment,
            OpenApiQueryParameters,
            "ogc-styles-openapi.json",
            fallbackSpec).ConfigureAwait(false);
    }

    private static async Task<IResult> GetStylesheet(
        string styleId,
        HttpContext context,
        IOgcStyleProjection projection,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default)
    {
        var options = ParseStylesheetRequest(context);
        if (options.Error is not null)
        {
            return options.Error;
        }

        var accessError = await AuthorizeStyleAsync(context, styleId, graphProvider, cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return accessError;
        }

        var stylesheet = await projection.GetPublishedStylesheetAsync(styleId, options.Encoding, cancellationToken).ConfigureAwait(false);
        if (stylesheet is null)
        {
            var logger = loggerFactory.CreateLogger("Honua.Protocols.Ogc.Api.Styles.OgcStylesEndpoints");
            OgcStylesLog.StyleNotFound(logger, styleId);
            return StandardErrorHelpers.CreateNotFound(context, $"Style '{styleId}' not found.");
        }

        stylesheet = await StyleDocumentWithheldFields.WithoutWithheldStylesheetAsync(context, styleId, stylesheet)
            .ConfigureAwait(false);

        // MapLibre sources/sprite/glyphs must be absolute (TileJSON 3.0.0 §3.2);
        // the derived SLD and drawingInfo encodings carry no endpoint URLs.
        // ?stored=true returns the stored document before address rewriting, glyphs injection, or zoom narrowing.
        var content = stylesheet.Encoding == OgcStyleEncoding.GlStyle && options.View == StylesheetView.Published
            ? StyleEndpointUrlResolver.Resolve(stylesheet.Content, StyleUrlContext.From(context))
            : stylesheet.Content;

        if (stylesheet.Diagnostics is { Count: > 0 })
        {
            context.Response.Headers["X-Style-Diagnostics"] =
                FormatDiagnosticHeader(stylesheet.Diagnostics);
        }

        var entityTag = stylesheet.CanonicalMapLibreJson is { Length: > 0 } canonical
            ? ServedStyleEntityTag.Of(stylesheet.StoredVersion, canonical)
            : null;
        return new VersionedTextResult(content, stylesheet.MediaType, entityTag);
    }

    private enum StylesheetView
    {
        Published,
        Stored
    }

    private sealed record StylesheetRequestOptions(OgcStyleEncoding Encoding, StylesheetView View, IResult? Error);

    private static StylesheetRequestOptions ParseStylesheetRequest(HttpContext context)
    {
        var validationError = OgcCommonUtilities.ValidateQueryParameters(context.Request, StylesheetQueryParameters);
        if (validationError is not null)
        {
            return new(OgcStyleEncoding.GlStyle, StylesheetView.Published, StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters."));
        }

        var (view, storedError) = ReadStylesheetView(context.Request);
        if (storedError is not null)
        {
            return new(OgcStyleEncoding.GlStyle, StylesheetView.Published, StandardErrorHelpers.CreateBadRequest(context, storedError));
        }

        var (requestedEncoding, formatError) = ReadStylesheetFormat(context.Request);
        if (formatError is not null)
        {
            return new(OgcStyleEncoding.GlStyle, StylesheetView.Published, StandardErrorHelpers.CreateBadRequest(context, formatError));
        }

        OgcStyleEncoding encoding;
        if (requestedEncoding is { } explicitEncoding)
        {
            encoding = explicitEncoding;
        }
        else if (!TryNegotiateEncoding(context, out encoding))
        {
            return new(OgcStyleEncoding.GlStyle, StylesheetView.Published, StandardErrorHelpers.CreateNotAcceptable(
                context,
                "Supported stylesheet media types are application/vnd.mapbox.style+json, application/vnd.ogc.sld+xml;version=1.0, application/vnd.ogc.sld+xml;version=1.1, and application/vnd.esri.drawinginfo+json."));
        }

        return view == StylesheetView.Stored && encoding != OgcStyleEncoding.GlStyle
            ? new(encoding, view, StandardErrorHelpers.CreateBadRequest(
                context,
                "Query parameter 'stored=true' is only supported for MapLibre JSON stylesheets."))
            : new(encoding, view, null);
    }

    private static (OgcStyleEncoding? Encoding, string? Error) ReadStylesheetFormat(HttpRequest request)
    {
        if (!request.Query.TryGetValue("f", out var values))
        {
            return (null, null);
        }

        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            return (null, "Query parameter 'f' must specify a single supported stylesheet format.");
        }

        var normalized = values[0]!.Trim();
        return MapStylesheetFormat(normalized) is { } encoding
            ? (encoding, null)
            : (null, $"Unsupported stylesheet format '{normalized}'. Supported values are mapbox, maplibre, sld10, sld11, and drawinginfo.");
    }

    private static OgcStyleEncoding? MapStylesheetFormat(string format) => format.ToLowerInvariant() switch
    {
        "mapbox" or "maplibre" or "glstyle" or "json" or "application/vnd.mapbox.style+json" => OgcStyleEncoding.GlStyle,
        "sld" or "sld10" or "sld1.0" or "application/vnd.ogc.sld+xml;version=1.0" => OgcStyleEncoding.Sld10,
        "sld11" or "sld1.1" or "application/vnd.ogc.sld+xml;version=1.1" => OgcStyleEncoding.Sld11,
        "drawinginfo" or "esri-drawing-info" or "application/vnd.esri.drawinginfo+json" => OgcStyleEncoding.GeoServicesDrawingInfo,
        _ => null
    };

    private static (StylesheetView View, string? Error) ReadStylesheetView(HttpRequest request)
    {
        if (!request.Query.TryGetValue("stored", out var values))
        {
            return (StylesheetView.Published, null);
        }

        return values.Count == 1 && bool.TryParse(values[0], out var parsed)
            ? (parsed ? StylesheetView.Stored : StylesheetView.Published, null)
            : (StylesheetView.Published, "Query parameter 'stored' must be 'true' or 'false'.");
    }

    internal static string FormatDiagnosticHeader(IReadOnlyList<string> diagnostics)
    {
        const string separator = " | ";
        var encoded = diagnostics.Select(EncodeDiagnosticHeaderValue).ToArray();
        var shown = DiagnosticHeaderLimit.CountThatFits(encoded, separator.Length);
        return shown == encoded.Length
            ? string.Join(separator, encoded)
            : string.Join(separator, encoded.Take(shown).Append(
                $"{(encoded.Length - shown).ToString(CultureInfo.InvariantCulture)} more diagnostics omitted"));
    }

    internal static string EncodeDiagnosticHeaderValue(string value)
    {
        var normalized = value.ReplaceLineEndings(" ");
        var bytes = Encoding.UTF8.GetBytes(normalized);
        var builder = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b is >= 0x20 and <= 0x7E and not (byte)'%')
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static async Task<IResult> GetStyleMetadata(
        string styleId,
        HttpContext context,
        string? f,
        IOgcStyleProjection projection,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        CancellationToken cancellationToken = default)
    {
        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context,
                f,
                MetadataQueryParameters,
                out var outputFormat,
                out var errorResult))
        {
            return errorResult!;
        }

        var accessError = await AuthorizeStyleAsync(context, styleId, graphProvider, cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return accessError;
        }

        var metadata = await projection.GetStyleMetadataAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (metadata is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Style '{styleId}' not found.");
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var links = BuildStylesheetLinks(baseUrl, styleId).ToBuilder();
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/styles/{Uri.EscapeDataString(styleId)}/metadata",
            rel: RelationTypes.Self,
            type: MediaTypes.Json,
            title: "Style metadata"));
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(styleId)}/queryables",
            rel: RelationTypes.DescribedBy,
            type: MediaTypes.SchemaJson,
            title: "Schema"));
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/maps/collections/{Uri.EscapeDataString(styleId)}/map",
            rel: RelationTypes.Preview,
            type: MediaTypes.Png,
            title: "Preview"));

        var response = new StyleMetadataResponse
        {
            Id = metadata.StyleId,
            Title = metadata.Title,
            Description = metadata.Description,
            Keywords = metadata.Keywords.Count > 0 ? metadata.Keywords.ToImmutableArray() : null,
            License = metadata.License,
            Version = metadata.Version,
            Links = links.ToImmutable()
        };

        return OgcCommonUtilities.FormatMetadataResponse(
            response,
            OgcStylesJsonContext.Default.StyleMetadataResponse,
            outputFormat,
            "Style metadata");
    }

    private static async Task<bool> IsStyleVisibleAsync(
        HttpContext context,
        string styleId,
        IMetadataV2GraphProvider graphProvider,
        CancellationToken cancellationToken)
        => await AuthorizeStyleAsync(context, styleId, graphProvider, cancellationToken).ConfigureAwait(false) is null;

    private static MetadataV2Object? ResolveStyleResource(MetadataV2GraphSnapshot snapshot, string styleId)
        => StyleDocumentWithheldFields.ResolveStyledResource(snapshot, styleId);

    private static bool IsMirroredLayerStyleId(string styleId)
    {
        const string Prefix = "style-layer-";
        return styleId.StartsWith(Prefix, StringComparison.Ordinal)
            && int.TryParse(styleId.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var storageLayerId)
            && storageLayerId > 0;
    }

    internal static async Task<IResult?> AuthorizeStyleAsync(
        HttpContext context,
        string styleId,
        IMetadataV2GraphProvider graphProvider,
        CancellationToken cancellationToken)
    {
        // Match OgcStyleProjection precedence: non-mirrored styles in the independent catalog
        // take precedence over same-named layer resources and retain public read behavior.
        if (!IsMirroredLayerStyleId(styleId)
            && context.RequestServices.GetService<IStyleCatalog>() is { } styleCatalog
            && await styleCatalog.GetStyleAsync(styleId, cancellationToken).ConfigureAwait(false) is not null)
        {
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resource = ResolveStyleResource(snapshot, styleId);
        if (resource is null)
        {
            // Standalone catalog styles have no layer policy and retain their existing
            // public read behavior.
            return null;
        }

        var service = StyledLayerAccess.PublishingService(snapshot, resource);

        if (!TenantScopeHelpers.IsTenantVisible(context, resource, service))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Style '{styleId}' not found.");
        }

        return await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, service, AccessScope.Read, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IResult?> AuthorizeStyleWriteAsync(
        HttpContext context,
        string? styleId,
        CancellationToken cancellationToken)
    {
        // OgcStyleProjection.DeleteStyleAsync always deletes from the independent catalog
        // rather than a per-layer style, so DELETE must always require standalone style write
        // authority regardless of whether a tenant layer shares the identifier.
        if (HttpMethods.IsDelete(context.Request.Method))
        {
            return AuthorizeStandaloneStyleWrite(context);
        }

        if (!string.IsNullOrWhiteSpace(styleId))
        {
            // Match OgcStyleProjection.ResolveStyledResourceAsync precedence: a non-mirrored
            // styleId present in the independent style catalog routes PUT to the catalog even
            // when a tenant layer shares the same name.
            if (!IsMirroredLayerStyleId(styleId)
                && context.RequestServices.GetService<IStyleCatalog>() is { } styleCatalog
                && await styleCatalog.GetStyleAsync(styleId, cancellationToken).ConfigureAwait(false) is not null)
            {
                return AuthorizeStandaloneStyleWrite(context);
            }

            var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
            if (graphProvider is not null)
            {
                var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
                var resource = StyleDocumentWithheldFields.ResolveStyledResource(snapshot, styleId);
                if (resource is not null)
                {
                    return ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(context, snapshot, resource)
                        ? null
                        : StandardErrorHelpers.CreateNotFound(context, $"Style '{styleId}' not found.");
                }
            }
        }

        return AuthorizeStandaloneStyleWrite(context);
    }

    private static IResult? AuthorizeStandaloneStyleWrite(HttpContext context)
    {
        var tenantOptions = context.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
        return PlatformAdminAuthorization.IsAuthorized(context.User, tenantOptions)
            ? null
            : StandardErrorHelpers.CreateForbidden(
                context,
                "Managing standalone catalog styles requires a platform administrator when multi-tenancy is enabled.");
    }

    private static async Task<IResult> UpdateStyle(
        string styleId,
        HttpContext context,
        IOgcStyleProjection projection,
        IOptions<LimitsOptions> limitsOptions,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default)
    {
        if (await AuthorizeStyleWriteAsync(context, styleId, cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var contentType = context.Request.ContentType;
        var isEsri = IsEsriDrawingInfoContentType(contentType);
        if (string.IsNullOrWhiteSpace(contentType)
            || (!IsGlStyleContentType(contentType) && !isEsri))
        {
            return StandardErrorHelpers.CreateUnsupportedMediaType(
                context,
                "manage-styles accepts MapLibre style JSON (application/vnd.mapbox.style+json or application/json) or Esri drawingInfo (application/vnd.esri.drawinginfo+json).");
        }

        var bodyRead = await RequestBodySizeGuard.ReadUtf8TextAsync(
            context,
            RequestBodySizeGuard.ResolveMaxBodyBytes(limitsOptions),
            cancellationToken).ConfigureAwait(false);
        if (bodyRead.TooLarge)
        {
            return bodyRead.ErrorResult!;
        }

        var body = bodyRead.Body;

        if (string.IsNullOrWhiteSpace(body))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                isEsri
                    ? "Request body must contain an Esri drawingInfo document."
                    : "Request body must contain a MapLibre style document.");
        }

        if (!IsValidStyleJson(body))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                isEsri
                    ? "drawingInfo is not valid JSON."
                    : "MapLibre style is not valid JSON.");
        }

        var strict = IsStrictRequested(context);
        ApplyPreferenceHeaderIfRequested(context, strict);
        var save = new StyleSave { StyleId = styleId, Body = body, IsDrawingInfo = isEsri, Options = new OgcStyleWriteOptions { Strict = strict } };
        var (rejection, result) = await SaveStyleAsync(save, context, projection).ConfigureAwait(false);
        if (rejection is not null)
        {
            return rejection;
        }

        var logger = loggerFactory.CreateLogger("Honua.Protocols.Ogc.Api.Styles.OgcStylesEndpoints");

        switch (result!.Status)
        {
            case OgcStyleUpdateStatus.Updated:
                OgcStylesLog.StyleUpdated(logger, styleId);
                await EvictStylesOutputCacheAsync(context, logger).ConfigureAwait(false);
                await EvictStyledLayersAsync(context, logger, StyledLayers(result)).ConfigureAwait(false);
                // Surface lossy-conversion warnings non-blockingly so the client can show them (the canonical
                // MapLibre was still stored). Mirrors the unsupportedSymbolizers[] contract.
                if (result.UnsupportedSymbolizers is { Count: > 0 })
                {
                    context.Response.Headers["X-Style-Unsupported-Symbolizers"] =
                        FormatDiagnosticHeader(result.UnsupportedSymbolizers);
                }

                return Results.NoContent();
            case OgcStyleUpdateStatus.NotFound:
                OgcStylesLog.StyleNotFound(logger, styleId);
                return StandardErrorHelpers.CreateNotFound(context, $"Style '{styleId}' not found.");
            case OgcStyleUpdateStatus.PreconditionFailed:
                OgcStylesLog.StyleUpdateRejected(logger, styleId, "a concurrent save landed first");
                return StaleStyle(context);
            default:
                OgcStylesLog.StyleUpdateRejected(logger, styleId, result.ErrorMessage ?? "invalid");
                var detail = result.ErrorMessage ?? "Style is invalid.";
                if (result.UnsupportedSymbolizers is { Count: > 0 })
                {
                    detail = $"{detail} Unsupported: {string.Join(" | ", result.UnsupportedSymbolizers)}";
                }

                return StandardErrorHelpers.CreateBadRequest(context, detail);
        }
    }

    private static async Task<IResult> CreateStyle(
        HttpContext context,
        IOgcStyleProjection projection,
        IOptions<LimitsOptions> limitsOptions,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default)
    {
        if (AuthorizeStandaloneStyleWrite(context) is { } denied)
        {
            return denied;
        }

        string? requestedStyleId = null;
        if (context.Request.Headers.TryGetValue("X-Style-Id", out var styleIdHeader))
        {
            requestedStyleId = styleIdHeader.ToString();
        }

        var contentType = context.Request.ContentType;
        if (string.IsNullOrWhiteSpace(contentType)
            || !IsGlStyleContentType(contentType))
        {
            return StandardErrorHelpers.CreateUnsupportedMediaType(
                context,
                "manage-styles create accepts only MapLibre style JSON (application/vnd.mapbox.style+json or application/json).");
        }

        var bodyRead = await RequestBodySizeGuard.ReadUtf8TextAsync(
            context,
            RequestBodySizeGuard.ResolveMaxBodyBytes(limitsOptions),
            cancellationToken).ConfigureAwait(false);
        if (bodyRead.TooLarge)
        {
            return bodyRead.ErrorResult!;
        }

        var body = bodyRead.Body;

        if (string.IsNullOrWhiteSpace(body))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Request body must contain a MapLibre style document.");
        }

        if (!IsValidStyleJson(body))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "MapLibre style is not valid JSON.");
        }

        var strict = IsStrictRequested(context);
        ApplyPreferenceHeaderIfRequested(context, strict);
        var result = await projection.CreateStyleAsync(requestedStyleId, body, strict, cancellationToken).ConfigureAwait(false);
        var logger = loggerFactory.CreateLogger("Honua.Protocols.Ogc.Api.Styles.OgcStylesEndpoints");

        switch (result.Status)
        {
            case OgcStyleCreateStatus.Created:
                var styleId = result.StyleId!;
                OgcStylesLog.StyleCreated(logger, styleId);
                await EvictStylesOutputCacheAsync(context, logger).ConfigureAwait(false);
                var baseUrl = BaseUrlResolver.GetBaseUrl(context);
                var location = $"{baseUrl}/ogc/styles/{Uri.EscapeDataString(styleId)}";
                context.Response.Headers.Location = location;
                var entry = new StyleEntry
                {
                    Id = styleId,
                    Links = BuildStylesheetLinks(baseUrl, styleId)
                };
                return Results.Json(
                    entry,
                    OgcStylesJsonContext.Default.StyleEntry,
                    contentType: MediaTypes.Json,
                    statusCode: StatusCodes.Status201Created);
            case OgcStyleCreateStatus.Conflict:
                OgcStylesLog.StyleCreateRejected(logger, result.ErrorMessage ?? "conflict");
                return StandardErrorHelpers.CreateConflict(context, result.ErrorMessage ?? "A style with that identifier already exists.");
            default:
                OgcStylesLog.StyleCreateRejected(logger, result.ErrorMessage ?? "invalid");
                return StandardErrorHelpers.CreateBadRequest(context, result.ErrorMessage ?? "MapLibre style is invalid.");
        }
    }

    private static async Task<IResult> DeleteStyle(
        string styleId,
        HttpContext context,
        IOgcStyleProjection projection,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default)
    {
        if (await AuthorizeStyleWriteAsync(context, styleId, cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var result = await projection.DeleteStyleAsync(styleId, cancellationToken).ConfigureAwait(false);
        var logger = loggerFactory.CreateLogger("Honua.Protocols.Ogc.Api.Styles.OgcStylesEndpoints");

        switch (result.Status)
        {
            case OgcStyleDeleteStatus.Deleted:
                OgcStylesLog.StyleDeleted(logger, styleId);
                await EvictStylesOutputCacheAsync(context, logger).ConfigureAwait(false);
                await EvictStyledLayersAsync(context, logger, result.AssociatedLayerIds).ConfigureAwait(false);
                return Results.NoContent();
            case OgcStyleDeleteStatus.Forbidden:
                return StandardErrorHelpers.CreateForbidden(context, result.ErrorMessage ?? $"Style '{styleId}' cannot be deleted through this surface.");
            default:
                OgcStylesLog.StyleNotFound(logger, styleId);
                return StandardErrorHelpers.CreateNotFound(context, result.ErrorMessage ?? $"Style '{styleId}' not found.");
        }
    }

    private static async Task EvictStylesOutputCacheAsync(HttpContext context, ILogger logger)
    {
        var cacheStore = context.RequestServices.GetService<IOutputCacheStore>();
        if (cacheStore is null)
        {
            return;
        }

        try
        {
            await cacheStore.EvictByTagAsync("ogc-styles", CancellationToken.None).ConfigureAwait(false);
        }
        // Intentionally generic: this is best-effort cache eviction after a style mutation
        // has already been committed; an eviction failure must only be logged, not fail the
        // request or leave the caller thinking the mutation itself failed.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcStylesLog.StylesCacheEvictionFailed(logger, ex);
        }
    }

    // A layer style write can retire the layer's saved presentation, and a catalog style write
    // or delete changes what its associated layers present. FeatureServer and MapServer metadata,
    // tiles and cached map output advertise both, so evict each layer as the endpoint that sets
    // a saved presentation does.
    private static async Task EvictStyledLayersAsync(HttpContext context, ILogger logger, IEnumerable<int> layerIds)
    {
        var invalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        var distinctLayerIds = layerIds.Distinct().ToArray();
        if (invalidator is null || distinctLayerIds.Length == 0)
        {
            return;
        }

        // One call, so a style shared by many layers sweeps the global tags and purges the CDN once.
        try
        {
            await invalidator.InvalidateServiceCatalogAsync(null, distinctLayerIds, CancellationToken.None).ConfigureAwait(false);
        }
        // Best effort, as for the styles tag above: the style write has committed.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcStylesLog.StyledLayerCacheEvictionFailed(logger, distinctLayerIds.Length, ex);
        }
    }

    private static IEnumerable<int> StyledLayers(OgcStyleUpdateResult result)
        => result.StorageLayerId is { } storageLayerId
            ? result.AssociatedLayerIds.Append(storageLayerId)
            : result.AssociatedLayerIds;

    private static ImmutableArray<Link> BuildStylesheetLinks(string baseUrl, string styleId)
    {
        var encoded = Uri.EscapeDataString(styleId);
        var stylesheetHref = $"{baseUrl}/ogc/styles/{encoded}";
        var links = ImmutableArray.CreateBuilder<Link>(5);
        links.Add(Link.Create(
            href: $"{stylesheetHref}?f=mapbox",
            rel: RelationTypes.Stylesheet,
            type: MediaTypes.GlStyle,
            title: "MapLibre stylesheet"));
        links.Add(Link.Create(
            href: $"{stylesheetHref}?f=sld10",
            rel: RelationTypes.Stylesheet,
            type: MediaTypes.Sld10,
            title: "SLD 1.0 stylesheet (derived)"));
        links.Add(Link.Create(
            href: $"{stylesheetHref}?f=sld11",
            rel: RelationTypes.Stylesheet,
            type: MediaTypes.Sld11,
            title: "SLD 1.1 stylesheet (derived)"));
        links.Add(Link.Create(
            href: $"{stylesheetHref}?f=drawinginfo",
            rel: RelationTypes.Stylesheet,
            type: MediaTypes.GeoServicesDrawingInfo,
            title: "Esri drawingInfo stylesheet (derived)"));
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/styles/{encoded}/metadata",
            rel: RelationTypes.DescribedBy,
            type: MediaTypes.Json,
            title: "Style metadata"));
        return links.ToImmutable();
    }

    private static bool TryNegotiateEncoding(HttpContext context, out OgcStyleEncoding encoding)
    {
        encoding = OgcStyleEncoding.GlStyle;

        var accept = context.Request.Headers.Accept;
        if (accept.Count == 0)
        {
            return true;
        }

        var preferences = new Dictionary<OgcStyleEncoding, (int Specificity, double Quality)>();
        ReadOnlySpan<OgcStyleEncoding> supportedEncodings =
        [
            OgcStyleEncoding.GlStyle,
            OgcStyleEncoding.Sld10,
            OgcStyleEncoding.Sld11,
            OgcStyleEncoding.GeoServicesDrawingInfo
        ];

        foreach (var headerValue in accept)
        {
            if (string.IsNullOrWhiteSpace(headerValue))
            {
                continue;
            }

            foreach (var token in headerValue.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (!MediaTypeHeaderValue.TryParse(token, out var media))
                {
                    continue;
                }

                var quality = media.Quality ?? 1d;
                var mediaType = (media.MediaType.Value ?? string.Empty).ToLowerInvariant();

                // application/json is an input compatibility alias; the emitted response
                // is application/vnd.mapbox.style+json. A q=0 alias therefore cannot
                // exclude that distinct vendor type when a wildcard accepts it.
                if (mediaType == "application/json")
                {
                    if (quality > 0d
                        && TryMatchRepresentationParameters(
                            media,
                            OgcStyleEncoding.GlStyle,
                            out var matchedParameterCount))
                    {
                        RecordPreference(
                            preferences,
                            OgcStyleEncoding.GlStyle,
                            specificity: 20 + matchedParameterCount,
                            quality);
                    }
                    continue;
                }

                if (mediaType is "*/*" or "application/*")
                {
                    var wildcardSpecificity = mediaType == "application/*" ? 10 : 0;
                    foreach (var supportedEncoding in supportedEncodings)
                    {
                        if (TryMatchRepresentationParameters(
                                media,
                                supportedEncoding,
                                out var matchedParameterCount))
                        {
                            RecordPreference(
                                preferences,
                                supportedEncoding,
                                wildcardSpecificity + matchedParameterCount,
                                quality);
                        }
                    }
                    continue;
                }

                if (mediaType == SldBaseMediaType)
                {
                    ReadOnlySpan<OgcStyleEncoding> sldEncodings =
                    [
                        OgcStyleEncoding.Sld10,
                        OgcStyleEncoding.Sld11
                    ];
                    foreach (var sldEncoding in sldEncodings)
                    {
                        if (TryMatchRepresentationParameters(
                                media,
                                sldEncoding,
                                out var matchedParameterCount))
                        {
                            RecordPreference(
                                preferences,
                                sldEncoding,
                                specificity: 30 + matchedParameterCount,
                                quality);
                        }
                    }
                    continue;
                }

                if (TryMapMediaType(mediaType, out var mappedEncoding)
                    && TryMatchRepresentationParameters(
                        media,
                        mappedEncoding,
                        out var concreteParameterCount))
                {
                    // A concrete emitted representation is more specific than the
                    // application/json compatibility alias. This lets an explicit
                    // GL style q=0 exclusion veto the alias while a positive alias still
                    // outranks application/* and */* ranges. An SLD version parameter
                    // further narrows the representation and must beat an unversioned
                    // range that maps to the same encoding.
                    RecordPreference(
                        preferences,
                        mappedEncoding,
                        specificity: 30 + concreteParameterCount,
                        quality);
                }
            }
        }

        var bestQuality = 0d;
        foreach (var candidate in supportedEncodings)
        {
            if (preferences.TryGetValue(candidate, out var preference)
                && preference.Quality > bestQuality)
            {
                bestQuality = preference.Quality;
                encoding = candidate;
            }
        }

        return bestQuality > 0d;
    }

    private static void RecordPreference(
        Dictionary<OgcStyleEncoding, (int Specificity, double Quality)> preferences,
        OgcStyleEncoding encoding,
        int specificity,
        double quality)
    {
        if (!preferences.TryGetValue(encoding, out var current)
            || specificity > current.Specificity
            || (specificity == current.Specificity && quality > current.Quality))
        {
            preferences[encoding] = (specificity, quality);
        }
    }

    private static bool TryMapMediaType(
        string mediaType,
        out OgcStyleEncoding encoding)
    {
        encoding = OgcStyleEncoding.GlStyle;
        switch (mediaType)
        {
            case "application/vnd.mapbox.style+json":
                encoding = OgcStyleEncoding.GlStyle;
                return true;
            case "application/vnd.esri.drawinginfo+json":
                encoding = OgcStyleEncoding.GeoServicesDrawingInfo;
                return true;
            default:
                return false;
        }
    }

    private static bool TryMatchRepresentationParameters(
        MediaTypeHeaderValue media,
        OgcStyleEncoding encoding,
        out int matchedParameterCount)
    {
        matchedParameterCount = 0;
        var expectedSldVersion = encoding switch
        {
            OgcStyleEncoding.Sld10 => "1.0",
            OgcStyleEncoding.Sld11 => "1.1",
            _ => null
        };
        var sawVersion = false;
        var sawCharset = false;

        foreach (var parameter in media.Parameters)
        {
            var name = parameter.Name.Value;
            if (string.Equals(name, "q", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = parameter.Value.Value?.Trim('"');
            if (string.Equals(name, "version", StringComparison.OrdinalIgnoreCase))
            {
                if (sawVersion
                    || expectedSldVersion is null
                    || !string.Equals(value, expectedSldVersion, StringComparison.Ordinal))
                {
                    return false;
                }

                sawVersion = true;
                matchedParameterCount++;
                continue;
            }

            if (string.Equals(name, "charset", StringComparison.OrdinalIgnoreCase))
            {
                if (sawCharset || !string.Equals(value, "utf-8", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                sawCharset = true;
                matchedParameterCount++;
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsValidStyleJson(string body)
    {
        try
        {
            using var _ = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsGlStyleContentType(string contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media))
        {
            return false;
        }

        var mediaType = media.MediaType.Value ?? string.Empty;
        return string.Equals(mediaType, "application/vnd.mapbox.style+json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEsriDrawingInfoContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType) || !MediaTypeHeaderValue.TryParse(contentType, out var media))
        {
            return false;
        }

        return string.Equals(media.MediaType.Value, "application/vnd.esri.drawinginfo+json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStrictRequested(HttpContext context)
    {
        if (context.Request.Query.TryGetValue("validate", out var validateValues) &&
            validateValues.Any(value =>
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "strict", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return context.Request.Headers["Prefer"]
            .Where(prefer => prefer is not null)
            .SelectMany(prefer => prefer!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Any(token => token.Split(';', 2)[0].Replace(" ", string.Empty, StringComparison.Ordinal)
                .Equals("handling=strict", StringComparison.OrdinalIgnoreCase));
    }

    private static void ApplyPreferenceHeaderIfRequested(HttpContext context, bool strict)
    {
        var preferHeaders = context.Request.Headers["Prefer"];
        if (preferHeaders.Count == 0)
        {
            return;
        }

        var tokens = preferHeaders
            .Where(prefer => prefer is not null)
            .SelectMany(prefer => prefer!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(token => token.Split(';', 2)[0].Replace(" ", string.Empty, StringComparison.Ordinal))
            .ToArray();

        if (tokens.Any(token => token.Equals("handling=strict", StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.Headers["Preference-Applied"] = "handling=strict";
        }
        else if (tokens.Any(token => token.Equals("handling=lenient", StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.Headers["Preference-Applied"] = strict ? "handling=strict" : "handling=lenient";
        }
    }
}
