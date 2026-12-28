// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Infrastructure.Models;
using Honua.Protocols.Stac.Models;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Stac;

internal static partial class SearchEndpoints
{
    private const string InvalidSearchBody = "The search request body is not valid JSON.";

    private static readonly FrozenDictionary<string, string> _searchMemberShapes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["bbox"] = "an array of 4 or 6 numbers",
        ["intersects"] = "a GeoJSON geometry object",
        ["datetime"] = "a string",
        ["collections"] = "an array of strings",
        ["ids"] = "an array of strings",
        ["limit"] = "an integer",
        ["fields"] = "an object with include and exclude string arrays",
        ["sortby"] = "an array of objects with field and direction",
        ["filter"] = "a CQL2 JSON object",
        ["filter-crs"] = "a string",
        ["filter-lang"] = "a string",
        ["token"] = "a string",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static async Task<(StacSearchRequest? Request, IResult? Error)> ReadSearchBodyAsync(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
        {
            return (null, StandardErrorHelpers.CreateUnsupportedMediaType(
                context,
                "STAC search POST requests must use Content-Type 'application/json'."));
        }

        try
        {
            var request = await context.Request.ReadFromJsonAsync(
                SearchRequestTypeInfo(context),
                context.RequestAborted).ConfigureAwait(false);
            var error = request switch
            {
                null => "The search request body must be a JSON object.",
                { UnknownMembers: { Count: > 0 } unknown } => $"Unknown search member '{unknown.Keys.First()}'.",
                _ => null
            };
            return error is null
                ? (request, null)
                : (null, StandardErrorHelpers.CreateBadRequest(context, error));
        }
        catch (JsonException ex)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, DescribeSearchBodyError(ex.Path)));
        }
    }

    // The HTTP JSON options carry the web defaults (case-insensitive names, numbers in strings) that body binding used.
    private static JsonTypeInfo<StacSearchRequest> SearchRequestTypeInfo(HttpContext context)
        => context.RequestServices
            .GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions
            .GetTypeInfo<StacSearchRequest>();

    private static string DescribeSearchBodyError(string? path)
    {
        var member = TopLevelMember(path);
        return member is not null && _searchMemberShapes.TryGetValue(member, out var shape)
            ? $"Search member '{member}' must be {shape}."
            : InvalidSearchBody;
    }

    private static string? TopLevelMember(string? path)
    {
        if (path is null || path.Length < 2 || path[0] != '$')
        {
            return null;
        }

        if (path.StartsWith("$['", StringComparison.Ordinal))
        {
            var end = path.IndexOf("']", 3, StringComparison.Ordinal);
            return end > 3 ? path[3..end] : null;
        }

        if (path[1] != '.')
        {
            return null;
        }

        var name = path[2..];
        var stop = name.IndexOfAny(['.', '[']);
        return stop >= 0 ? name[..stop] : name;
    }
}
