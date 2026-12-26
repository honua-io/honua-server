// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Configuration;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Common;

internal readonly record struct FormatOption(string QueryValue, string MediaType, string Title);

internal readonly struct OgcFormatLinks(HttpRequest request, string basePath, string outputFormat)
{
    public IQueryCollection Parameters { get; init; } = request.Query;

    public void AppendTo(ImmutableArray<Link>.Builder links, ImmutableArray<FormatOption> formats, string title)
    {
        // The self link retains the raw query, including its original escaping and format key.
        links.Add(Link.Create(
            href: $"{basePath}{request.QueryString}",
            rel: RelationTypes.Self,
            type: outputFormat,
            title: title));
        AppendAlternates(links, formats);
    }

    public void AppendAlternates(ImmutableArray<Link>.Builder links, ImmutableArray<FormatOption> formats)
    {
        string? query = null;
        foreach (var format in formats)
        {
            if (string.Equals(format.MediaType, outputFormat, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            query ??= BuildAlternateQuery(Parameters);
            var href = string.IsNullOrWhiteSpace(format.QueryValue)
                ? string.Concat(basePath, query)
                : string.Concat(basePath, query, query.Length == 0 ? "?f=" : "&f=", Uri.EscapeDataString(format.QueryValue));
            links.Add(Link.Create(href, RelationTypes.Alternate, format.MediaType, format.Title));
        }
    }

    private static string BuildAlternateQuery(IQueryCollection parameters)
    {
        StringBuilder? query = null;
        foreach (var param in parameters)
        {
            if (string.Equals(param.Key, "f", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = param.Value.ToString();
            if (value.Length == 0)
            {
                continue;
            }

            query ??= new StringBuilder();
            query.Append(query.Length == 0 ? '?' : '&')
                .Append(Uri.EscapeDataString(param.Key)).Append('=').Append(Uri.EscapeDataString(value));
        }

        return query?.ToString() ?? string.Empty;
    }
}

internal static class OgcCommonUtilities
{
    private static readonly IReadOnlyDictionary<string, string> _featureFormatParameters =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["json"] = MediaTypes.Json,
            ["geojson"] = MediaTypes.GeoJson,
            ["gml"] = MediaTypes.Gml,
            ["xml"] = MediaTypes.Gml,
            ["csv"] = MediaTypes.Csv,
            ["html"] = MediaTypes.Html
        };

    private static readonly IReadOnlyDictionary<string, string> _metadataFormatParameters =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["json"] = MediaTypes.Json,
            ["html"] = MediaTypes.Html
        };

    private static readonly string[] _featureSupportedMediaTypes =
    [
        MediaTypes.GeoJson,
        MediaTypes.Json,
        MediaTypes.Gml,
        MediaTypes.Csv,
        MediaTypes.Html
    ];

    private static readonly string[] _metadataSupportedMediaTypes =
    [
        MediaTypes.Json,
        MediaTypes.Html
    ];

    public static readonly ImmutableArray<FormatOption> MetadataFormats = ImmutableArray.Create(
        new FormatOption("json", MediaTypes.Json, "JSON"),
        new FormatOption("html", MediaTypes.Html, "HTML"));

    private static readonly ICommonQueryValidator DefaultQueryValidator =
        new Honua.Core.Features.Validation.CommonQueryValidator(
            Microsoft.Extensions.Options.Options.Create(new Honua.Core.Configuration.LimitsOptions()));

    public static BadRequest<string>? ValidateQueryParameters(HttpRequest request, IReadOnlySet<string> allowedParameters)
    {
        var validator = request.HttpContext.RequestServices?.GetService<ICommonQueryValidator>() ?? DefaultQueryValidator;
        var error = QueryParameterValidationHelpers.GetValidationError(
            validator,
            request.Query.Keys.ToArray(),
            allowedParameters);
        return error == null ? null : TypedResults.BadRequest(error);
    }

    public static bool TryGetOutputFormat(
        string? formatParameter,
        HttpContext context,
        bool isFeatureContent,
        out string outputFormat,
        out IResult? error)
    {
        var parameterMap = isFeatureContent ? _featureFormatParameters : _metadataFormatParameters;
        var supportedMediaTypes = isFeatureContent ? _featureSupportedMediaTypes : _metadataSupportedMediaTypes;
        var defaultMediaType = isFeatureContent ? MediaTypes.GeoJson : MediaTypes.Json;

        return TryGetOutputFormat(
            formatParameter,
            context,
            parameterMap,
            supportedMediaTypes,
            defaultMediaType,
            out outputFormat,
            out error);
    }

    public static bool TryGetOutputFormat(
        string? formatParameter,
        HttpContext context,
        IReadOnlyDictionary<string, string> formatParameterMap,
        IReadOnlyList<string> supportedMediaTypes,
        string defaultMediaType,
        out string outputFormat,
        out IResult? error)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(formatParameterMap);
        ArgumentNullException.ThrowIfNull(supportedMediaTypes);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultMediaType);

        outputFormat = defaultMediaType;
        error = null;

        if (!string.IsNullOrWhiteSpace(formatParameter))
        {
            var normalized = formatParameter.Trim();
            if (formatParameterMap.TryGetValue(normalized, out var mappedMediaType) &&
                supportedMediaTypes.Any(mediaType => string.Equals(mediaType, mappedMediaType, StringComparison.OrdinalIgnoreCase)))
            {
                outputFormat = mappedMediaType;
                return true;
            }

            var supportedFormats = formatParameterMap
                .Where(pair => supportedMediaTypes.Any(mediaType =>
                    string.Equals(mediaType, pair.Value, StringComparison.OrdinalIgnoreCase)))
                .Select(static pair => pair.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase);
            error = TypedResults.BadRequest(
                $"Unsupported format '{formatParameter}'. Supported formats: {string.Join(", ", supportedFormats)}.");
            return false;
        }

        var acceptHeader = context.Request.Headers.Accept;
        if (StringValues.IsNullOrEmpty(acceptHeader))
        {
            return true;
        }

        var acceptRanges = ContentNegotiationHelpers.ParseAcceptHeader(acceptHeader);
        if (acceptRanges.IsDefaultOrEmpty)
        {
            error = Results.StatusCode(StatusCodes.Status406NotAcceptable);
            return false;
        }

        if (ContentNegotiationHelpers.TrySelectBestMediaType(supportedMediaTypes, acceptHeader, out var selected))
        {
            outputFormat = selected;
            return true;
        }

        error = Results.StatusCode(StatusCodes.Status406NotAcceptable);
        return false;
    }

    public static IResult CreateFormatError(HttpContext context, IResult? formatError)
    {
        if (formatError is BadRequest<string> badRequest)
        {
            return StandardErrorHelpers.CreateBadRequest(context, badRequest.Value ?? "Invalid format.");
        }

        if (formatError is IStatusCodeHttpResult statusCodeResult && statusCodeResult.StatusCode.HasValue)
        {
            return StandardErrorHelpers.CreateNotAcceptable(context, "Requested format is not acceptable.");
        }

        return StandardErrorHelpers.CreateBadRequest(context, "Invalid format.");
    }

    public static string? GetQueryValue(HttpRequest request, string key, bool trim = true)
    {
        if (!request.Query.TryGetValue(key, out var values))
        {
            return null;
        }

        var value = values.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return trim ? value.Trim() : value;
    }

    public static ImmutableArray<Link> BuildFormatLinks(
        HttpRequest request,
        string basePath,
        string outputFormat,
        ImmutableArray<FormatOption> formats,
        string title)
    {
        var links = ImmutableArray.CreateBuilder<Link>(formats.Length);
        new OgcFormatLinks(request, basePath, outputFormat).AppendTo(links, formats, title);
        return links.DrainToImmutable();
    }

    public static ImmutableArray<Link> AddAlternateLinks(
        ImmutableArray<Link> existing,
        HttpRequest request,
        string basePath,
        string outputFormat,
        ImmutableArray<FormatOption> formats)
    {
        var links = ImmutableArray.CreateBuilder<Link>(existing.Length + Math.Max(0, formats.Length - 1));
        links.AddRange(existing);
        new OgcFormatLinks(request, basePath, outputFormat).AppendAlternates(links, formats);
        return links.DrainToImmutable();
    }

    public static IResult FormatMetadataResponse<T>(
        T payload,
        JsonTypeInfo<T> typeInfo,
        string outputFormat,
        string title,
        string? jsonContentType = null)
    {
        if (string.Equals(outputFormat, MediaTypes.Html, StringComparison.OrdinalIgnoreCase))
        {
            var json = JsonSerializer.Serialize(payload, typeInfo);
            var html = BuildHtmlDocument(title, json);
            return Results.Text(html, MediaTypes.Html);
        }

        var contentType = string.IsNullOrWhiteSpace(jsonContentType)
            ? (string.Equals(outputFormat, MediaTypes.SchemaJson, StringComparison.OrdinalIgnoreCase)
                ? MediaTypes.SchemaJson
                : MediaTypes.Json)
            : jsonContentType;
        return Results.Json(payload, typeInfo, contentType: contentType);
    }

    private static string BuildHtmlDocument(string title, string json)
    {
        var encodedTitle = WebUtility.HtmlEncode(title);
        var encodedJson = WebUtility.HtmlEncode(json);

        // Extract navigation links from the JSON for a browsable interface
        var navLinks = ExtractLinksForHtml(json);

        return $@"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""utf-8"" />
    <meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
    <title>{encodedTitle} - OGC API</title>
    <style>
        * {{ box-sizing: border-box; }}
        body {{ font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; margin: 0; padding: 20px 40px; color: #1a1a1a; background: #fafafa; }}
        .header {{ border-bottom: 2px solid #0077b6; padding-bottom: 12px; margin-bottom: 20px; }}
        .header h1 {{ margin: 0; color: #0077b6; font-size: 1.5em; }}
        .header .badge {{ display: inline-block; background: #0077b6; color: #fff; padding: 2px 8px; border-radius: 3px; font-size: 0.75em; margin-left: 8px; vertical-align: middle; }}
        nav {{ background: #fff; border: 1px solid #e0e0e0; border-radius: 6px; padding: 12px 16px; margin-bottom: 20px; }}
        nav h2 {{ margin: 0 0 8px 0; font-size: 0.9em; color: #555; text-transform: uppercase; letter-spacing: 0.5px; }}
        nav ul {{ list-style: none; padding: 0; margin: 0; display: flex; flex-wrap: wrap; gap: 8px; }}
        nav li a {{ display: inline-block; padding: 4px 12px; background: #e8f4f8; border-radius: 4px; text-decoration: none; color: #0077b6; font-size: 0.9em; }}
        nav li a:hover {{ background: #0077b6; color: #fff; }}
        nav li a .rel {{ color: #888; font-size: 0.8em; }}
        .json-container {{ background: #fff; border: 1px solid #e0e0e0; border-radius: 6px; max-height: 75vh; overflow: auto; }}
        pre {{ margin: 0; padding: 16px; font-size: 0.85em; line-height: 1.5; white-space: pre-wrap; word-wrap: break-word; }}
    </style>
</head>
<body>
    <div class=""header"">
        <h1>{encodedTitle}<span class=""badge"">OGC API</span></h1>
    </div>
    {navLinks}
    <div class=""json-container"">
        <pre><code>{encodedJson}</code></pre>
    </div>
</body>
</html>";
    }

    private static string ExtractLinksForHtml(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("links", out var linksElement) ||
                linksElement.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            sb.Append("<nav><h2>Links</h2><ul>");

            foreach (var link in linksElement.EnumerateArray())
            {
                var href = link.TryGetProperty("href", out var hrefProp) ? hrefProp.GetString() : null;
                var rel = link.TryGetProperty("rel", out var relProp) ? relProp.GetString() : null;
                var linkTitle = link.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;

                if (string.IsNullOrEmpty(href) || !IsSafeHtmlHref(href))
                {
                    continue;
                }

                // Only show HTML-navigable links
                var type = link.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                var displayTitle = WebUtility.HtmlEncode(linkTitle ?? rel ?? href);
                var relLabel = !string.IsNullOrEmpty(rel) ? $" <span class=\"rel\">[{WebUtility.HtmlEncode(rel)}]</span>" : string.Empty;
                var htmlHref = RequestsHtmlRendition(rel, type)
                    ? ToHtmlNavigationHref(href, rel)
                    : href;

                sb.Append($"<li><a href=\"{WebUtility.HtmlEncode(htmlHref)}\">{displayTitle}{relLabel}</a></li>");
            }

            sb.Append("</ul></nav>");
            return sb.ToString();
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Best-effort navigation enhancement: if the payload cannot be parsed
            // or a link field carries an unexpected JSON value kind, omit the link
            // bar rather than fail the HTML response.
            return string.Empty;
        }
    }

    // Content links point at an encoding (a 3D Tiles tileset, an I3S layer) that has no HTML rendition.
    private static bool RequestsHtmlRendition(string? rel, string? type)
        => type != null
            && !type.Contains("html", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(rel, RelationTypes.GeoVolumesAccess, StringComparison.Ordinal);

    // Links on an HTML page navigate as HTML, so their format becomes html. Alternate links
    // name another representation of the same resource and keep their own format.
    internal static string ToHtmlNavigationHref(string href, string? rel)
    {
        if (string.Equals(rel, "alternate", StringComparison.OrdinalIgnoreCase))
        {
            return href;
        }

        var fragmentStart = href.IndexOf('#', StringComparison.Ordinal);
        var fragment = fragmentStart >= 0 ? href[fragmentStart..] : string.Empty;
        var withoutFragment = fragmentStart >= 0 ? href[..fragmentStart] : href;
        var queryStart = withoutFragment.IndexOf('?', StringComparison.Ordinal);
        var path = queryStart >= 0 ? withoutFragment[..queryStart] : withoutFragment;
        var parameters = queryStart >= 0
            ? withoutFragment[(queryStart + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(static parameter => !IsFormatParameter(parameter))
            : [];
        return $"{path}?{string.Join('&', parameters.Append("f=html"))}{fragment}";
    }

    private static bool IsFormatParameter(string parameter)
        => parameter.Equals("f", StringComparison.OrdinalIgnoreCase)
           || parameter.StartsWith("f=", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSafeHtmlHref(string? href)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return false;
        }

        // Browsers ignore ASCII whitespace/control characters when sniffing URI schemes.
        var compacted = StripControlAndWhitespace(href);
        if (compacted.Length == 0
            || compacted[0] == '\\'
            || compacted.StartsWith("//", StringComparison.Ordinal)
            || compacted.StartsWith("/\\", StringComparison.Ordinal))
        {
            return false;
        }

        if (compacted[0] is '/' or '?' or '#')
        {
            return true;
        }

        var colon = compacted.IndexOf(':');
        if (colon < 0)
        {
            return true;
        }

        var delimiter = compacted.AsSpan().IndexOfAny('/', '?', '#');
        if (delimiter >= 0 && delimiter < colon)
        {
            return true;
        }

        return Uri.TryCreate(compacted, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }

    private static string StripControlAndWhitespace(string value)
    {
        var buffer = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch > 0x20 && ch != 0x7F)
            {
                buffer.Append(ch);
            }
        }

        return buffer.ToString();
    }

    internal const int MaxCollectionProjectionConcurrency = RequestFanOut.MaxConcurrency;

    public static async Task<ImmutableArray<TProjection>> ProjectWithLimitedConcurrencyAsync<TSource, TProjection>(
        IReadOnlyList<TSource> source,
        Func<TSource, CancellationToken, Task<TProjection>> projector,
        CancellationToken cancellationToken)
        where TProjection : class
        => [.. await RequestFanOut.SelectAsync(source, projector, cancellationToken).ConfigureAwait(false)];
}
