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
        var parameters = QueryString.Create(PageParameters(query, limit));
        var format = GetFormatParameter(outputFormat);
        var path = basePath;

        string PageUrl(int offset) => string.Create(CultureInfo.InvariantCulture,
            $"{path}{parameters.Value}&offset={offset}{(format is null ? "" : "&f=")}{format}");

        if (offsets.Previous is int previous)
        {
            links.Add(Link.Create(PageUrl(previous), RelationTypes.Prev, outputFormat, "Previous page"));
        }

        if (offsets.Next is int next)
        {
            links.Add(Link.Create(PageUrl(next), RelationTypes.Next, outputFormat, "Next page"));
        }
    }

    private static IEnumerable<KeyValuePair<string, StringValues>> PageParameters(IQueryCollection parameters, int limit)
    {
        foreach (var pair in parameters)
        {
            if (!pair.Key.Equals("offset", StringComparison.OrdinalIgnoreCase) &&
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
