// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.Ogc.Api.Features;

internal readonly struct OgcItemsPageLinks(IQueryCollection query, string basePath, string outputFormat)
{
    public void AppendTo(ImmutableArray<Link>.Builder links, int limit, (int? Previous, int? Next) offsets)
    {
        var pagePath = PagePath(limit);
        if (offsets.Previous is int previous)
        {
            links.Add(Link.Create(PageUrl(pagePath, "offset", previous), RelationTypes.Prev, outputFormat, "Previous page"));
        }

        if (offsets.Next is int next)
        {
            links.Add(Link.Create(PageUrl(pagePath, "offset", next), RelationTypes.Next, outputFormat, "Next page"));
        }
    }

    public void AppendCursor(ImmutableArray<Link>.Builder links, int limit, long cursor)
        => links.Add(Link.Create(
            PageUrl(PagePath(limit), OgcFeaturesQueryHandler.CursorQueryParameter, cursor),
            RelationTypes.Next, outputFormat, "Next page"));

    private string PagePath(int limit) => basePath + QueryString.Create(PageParameters(query, limit)).Value;

    private string PageUrl(string pagePath, string position, long value)
    {
        var format = GetFormatParameter(outputFormat);
        return string.Create(CultureInfo.InvariantCulture,
            $"{pagePath}&{position}={value}{(format is null ? "" : "&f=")}{format}");
    }

    private static IEnumerable<KeyValuePair<string, StringValues>> PageParameters(IQueryCollection parameters, int limit)
    {
        foreach (var pair in parameters)
        {
            if (!pair.Key.Equals("offset", StringComparison.OrdinalIgnoreCase) &&
                !pair.Key.Equals(OgcFeaturesQueryHandler.CursorQueryParameter, StringComparison.OrdinalIgnoreCase) &&
                !pair.Key.Equals("limit", StringComparison.OrdinalIgnoreCase) &&
                !pair.Key.Equals("f", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(pair.Value))
            {
                yield return pair;
            }
        }

        yield return new("limit", limit.ToString(CultureInfo.InvariantCulture));
    }

    private static string? GetFormatParameter(string mediaType)
    {
        foreach (var format in OgcFeaturesUtilities.FeatureFormats)
        {
            if (format.MediaType.Equals(mediaType, StringComparison.OrdinalIgnoreCase))
            {
                return format.QueryValue;
            }
        }

        return null;
    }
}
