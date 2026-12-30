// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Http.Features;
using FeatureCollection = Honua.Protocols.Ogc.Common.FeatureCollection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.Ogc.Api.Features;

internal static partial class FeaturesEndpoints
{
    internal const string AdHocQueryPath = "/ogc/features/query";

    private const string AdHocQueryMembers =
        "collections, filter, filter-lang, filter-crs, properties, sortby, limit, title and description";

    private static readonly string[] _adHocBodyOnlyMembers = ["filter", "filter-lang", "filter-crs", "properties", "sortby"];

    public static IEndpointRouteBuilder MapAdHocQueryEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/ogc/features/query", HandleAdHocQuery)
            .WithDisplayName("OGC API Features Ad-hoc Query")
            .WithName("ItemsAdHocQuery")
            .WithSummary("Get features with the filter in the request body")
            .WithDescription(
                "Reads one collection as its items resource does, with the filter, property list and sort order "
                + "in a JSON body, so that a filter can be longer than an address allows.")
            .WithTags("OGC API Features")
            .Accepts<AdHocQueryRequest>(MediaTypes.Json, "application/ogc-query+json")
            .Produces<FeatureCollection>(200, MediaTypes.GeoJson)
            .Produces<FeatureCollection>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Gml)
            .Produces<string>(200, MediaTypes.Csv)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(400)
            .Produces(404)
            .Produces(415)
            .AllowAnonymous();

        return endpoints;
    }

    private static async Task<IResult> HandleAdHocQuery(HttpContext context, OgcFeaturesQueryHandler queryHandler)
    {
        if (!context.Request.HasJsonContentType())
        {
            return StandardErrorHelpers.CreateUnsupportedMediaType(context, "The query body must be JSON.");
        }

        AdHocQueryRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync(
                AdHocQueryJsonContext.Default.AdHocQueryRequest, context.RequestAborted);
        }
        catch (JsonException)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, $"The query body is not a valid query. It is a JSON object with the members {AdHocQueryMembers}.");
        }

        if (RejectAdHocQuery(body, context.Request.Query) is { } error)
        {
            return StandardErrorHelpers.CreateBadRequest(context, error);
        }

        var collectionId = body!.Collections![0];
        context.Request.RouteValues["collectionId"] = collectionId;
        var address = new AdHocQueryAddress(context.Request.Query);
        context.Features.Set(address);
        var query = CombineWithAddress(body, address.Parameters);
        context.Features.Set<IQueryFeature>(new QueryFeature(query));

        return await HandleGetItems(
            collectionId, context, Value("f"), Value("limit"), Value("offset"), Value("bbox"), Value("datetime"),
            Value("filter"), Value("ids"), Value("properties"), Value("sortby"), Value("crs"), queryHandler);

        string? Value(string name) => query.TryGetValue(name, out var value) ? value.ToString() : null;
    }

    private static string? RejectAdHocQuery(AdHocQueryRequest? body, IQueryCollection address)
    {
        if (body?.Collections is not { Length: 1 } collections || string.IsNullOrWhiteSpace(collections[0]))
        {
            return "collections must name exactly one collection. A query over several collections is not supported.";
        }

        if (body.Filter is { ValueKind: not (JsonValueKind.Object or JsonValueKind.String or JsonValueKind.Null) })
        {
            return "filter must be a CQL2 JSON object or a CQL2 text string.";
        }

        if (body.Properties is { } requestedProperties && requestedProperties.Any(string.IsNullOrWhiteSpace))
        {
            return "properties must not contain null or empty attribute names.";
        }

        if (body.Properties is { } properties
            && properties.All(static name => name.Equals("geometry", StringComparison.OrdinalIgnoreCase)))
        {
            return "properties must name at least one attribute. The geometry is always returned.";
        }

        return _adHocBodyOnlyMembers.FirstOrDefault(address.ContainsKey) is { } misplaced
            ? $"{misplaced} belongs in the query body, not in the address."
            : null;
    }

    // The address keeps what a paging link carries, so its limit wins over the one in the body.
    private static QueryCollection CombineWithAddress(AdHocQueryRequest body, IQueryCollection address)
    {
        var parameters = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        Add("limit", body.Limit?.ToString(CultureInfo.InvariantCulture));
        foreach (var (name, value) in address)
        {
            parameters[name] = value;
        }

        if (body.Filter is { ValueKind: not JsonValueKind.Null } filter)
        {
            var isJson = filter.ValueKind == JsonValueKind.Object;
            Add("filter", filter.ToString());
            Add("filter-lang", body.FilterLang ?? (isJson ? "cql2-json" : "cql2-text"));
            Add("filter-crs", body.FilterCrs);
        }

        Add("properties", body.Properties is { } names
            ? string.Join(',', names.Where(name => !name.Equals("geometry", StringComparison.OrdinalIgnoreCase)))
            : null);
        Add("sortby", body.Sortby is { } keys ? string.Join(',', keys) : null);
        return new QueryCollection(parameters);

        void Add(string name, string? value)
        {
            if (value is not null)
            {
                parameters[name] = value;
            }
        }
    }
}

// The parameters of an ad-hoc query as sent in its address. Links repeat these and never the body.
internal sealed record AdHocQueryAddress(IQueryCollection Parameters);
