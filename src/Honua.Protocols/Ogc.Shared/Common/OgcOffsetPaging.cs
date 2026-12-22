// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Ogc.Common;

internal readonly record struct OgcPagedResult(string Path, string MediaType, int NumberMatched);

internal readonly record struct OgcPage(int Limit, int Offset);

internal static class OgcOffsetPaging
{
    private const int DefaultLimit = 10;
    private const int FallbackMaxLimit = 1_000;

    internal static int ResolveMaxLimit(HttpContext? context)
        => context?.RequestServices?.GetService<IOptions<LimitsOptions>>()?.Value.MaxPageSize is > 0 and var configured
            ? configured
            : FallbackMaxLimit;

    internal static int ResolveDefaultLimit(int maxLimit) => Math.Min(DefaultLimit, maxLimit);

    internal static (OgcPage Page, string? Error) Parse(int? limit, int? offset, int maxLimit)
    {
        // OGC API - Features Part 1 section 7.15.4: a limit above the maximum SHALL NOT result in an
        // error; the maximum is used instead, and the paging links carry the applied value.
        var page = new OgcPage(Math.Min(limit ?? ResolveDefaultLimit(maxLimit), maxLimit), offset ?? 0);
        var error = page switch
        {
            { Limit: < 1 } => "limit must be greater than or equal to 1.",
            { Offset: < 0 } => "offset must be greater than or equal to 0.",
            _ => null,
        };
        return (page, error);
    }

    internal static IEnumerable<Link> BuildPageLinks(HttpRequest request, OgcPagedResult result, OgcPage page)
    {
        var nextOffset = (long)page.Offset + page.Limit;
        if (nextOffset < result.NumberMatched)
        {
            yield return Link.Create(
                BuildHref(request, result.Path, page with { Offset = (int)nextOffset }),
                RelationTypes.Next,
                result.MediaType,
                "Next page");
        }

        if (page.Offset > 0)
        {
            yield return Link.Create(
                BuildHref(request, result.Path, page with { Offset = Math.Max(0, page.Offset - page.Limit) }),
                RelationTypes.Prev,
                result.MediaType,
                "Previous page");
        }
    }

    private static string BuildHref(HttpRequest request, string path, OgcPage page)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        query["limit"] = page.Limit.ToString(CultureInfo.InvariantCulture);
        query["offset"] = page.Offset.ToString(CultureInfo.InvariantCulture);
        return QueryHelpers.AddQueryString(
            path,
            query.SelectMany(pair => pair.Value.Select(value => new KeyValuePair<string, string?>(pair.Key, value))));
    }
}
