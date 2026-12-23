// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler
{
    internal const string OffsetCapHeader = "Honua-Paging-Limit";
    internal const string CursorQueryParameter = "cursor";

    private readonly record struct ItemsPagingState
    {
        public int Limit { get; init; }
        public int Offset { get; init; }
        public int MaxOffset { get; init; }
        public bool HasMoreResults { get; init; }
        public long? NextCursor { get; init; }
        public long? AfterCursor { get; init; }
        public bool CursorContinuationAvailable { get; init; }

        public bool ContinuesWithCursor
            => HasMoreResults && NextCursor.HasValue && (AfterCursor.HasValue || (long)Offset + Limit > MaxOffset);

        public bool StoppedAtOffsetCap
            => HasMoreResults && !AfterCursor.HasValue && (long)Offset + Limit > MaxOffset
                && !NextCursor.HasValue && !CursorContinuationAvailable;
    }

    private readonly record struct ItemsLinkFormat(string BasePath, string OutputFormat);

    private readonly record struct ItemsLinkTarget(
        HttpRequest Request,
        string CollectionId,
        ItemsLinkFormat Format);

    private readonly record struct CursorParseResult(long? Cursor, string? Error)
    {
        public bool IsValid => Error is null;
    }

    private readonly record struct ItemsLastObjectIdSource
    {
        public PagedQueryResult<RawGeoServicesFeature>? RawPoints { get; init; }
        public PagedQueryResult<RawGeoJsonFeature>? RawGeoJson { get; init; }
        public PagedQueryResult<EncodedGeoJsonFeature>? PagedEncoded { get; init; }
        public PagedQueryResult<Feature>? PagedFeatures { get; init; }
        public QueryResult<EncodedGeoJsonFeature>? Encoded { get; init; }
        public QueryResult<Feature>? Features { get; init; }
        public QueryResult<GmlFeature>? Gml { get; init; }
    }

    private readonly record struct ItemsPageCursor(int Limit, int? Offset, long? Cursor);

    private static bool CanUseKeysetCursor(MetadataV2Object resource, string? sortby)
        => string.IsNullOrWhiteSpace(sortby)
            && resource.FindPrimaryIdField() is { Type: MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger };

    private static CursorParseResult ParseCursorParameter(IQueryCollection query)
    {
        if (!query.TryGetValue(CursorQueryParameter, out var raw))
        {
            return new CursorParseResult(null, null);
        }

        return long.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? new CursorParseResult(parsed, null)
            : new CursorParseResult(null, "cursor must be a valid integer.");
    }

    private static long? ResolveLastObjectId(in ItemsLastObjectIdSource source)
    {
        if (source.RawPoints is { Items.Length: > 0 } rp) return rp.Items[^1].Id;
        if (source.RawGeoJson is { Items.Length: > 0 } rg) return rg.Items[^1].Id;
        if (source.PagedEncoded is { Items.Length: > 0 } pe) return pe.Items[^1].Id;
        if (source.PagedFeatures is { Items.Length: > 0 } pf) return pf.Items[^1].Id;
        if (source.Encoded is { Items.Length: > 0 } e) return e.Items[^1].Id;
        if (source.Features is { Items.Length: > 0 } f) return f.Items[^1].Id;
        if (source.Gml is { Items.Length: > 0 } g) return g.Items[^1].Id;
        return null;
    }

    private static void SignalOffsetCap(HttpResponse response, ItemsPagingState paging)
    {
        if (!paging.StoppedAtOffsetCap)
        {
            return;
        }

        response.Headers[OffsetCapHeader] = string.Create(
            CultureInfo.InvariantCulture,
            $"Limits:Query:MaxOffset={paging.MaxOffset}; no page beyond this offset is served. Narrow with bbox, datetime or filter, or export the collection.");
    }

    private static ImmutableArray<Link> BuildItemsLinks(ItemsLinkTarget target, ItemsPagingState paging)
    {
        var links = OgcCommonUtilities.BuildFormatLinks(
            target.Request,
            target.Format.BasePath,
            target.Format.OutputFormat,
            OgcFeaturesUtilities.FeatureFormats,
            "Items").ToBuilder();

        AddItemsPagingLinks(links, target, paging);

        var baseUrl = BaseUrlResolver.GetBaseUrl(target.Request);
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(target.CollectionId)}/queryables",
            rel: RelationTypes.Queryables,
            type: MediaTypes.SchemaJson,
            title: "Queryables schema"));

        return links.ToImmutable();
    }

    private static void AddItemsPagingLinks(
        ImmutableArray<Link>.Builder links,
        ItemsLinkTarget target,
        ItemsPagingState paging)
    {
        if (!paging.AfterCursor.HasValue && paging.Offset > 0)
        {
            var prevOffset = Math.Max(0, paging.Offset - paging.Limit);
            links.Add(Link.Create(
                href: BuildPagedUrl(target, new ItemsPageCursor(paging.Limit, prevOffset, null)),
                rel: RelationTypes.Prev,
                type: target.Format.OutputFormat,
                title: "Previous page"));
        }

        var nextOffset = (long)paging.Offset + paging.Limit;
        if (paging.HasMoreResults && !paging.AfterCursor.HasValue && nextOffset <= paging.MaxOffset)
        {
            links.Add(Link.Create(
                href: BuildPagedUrl(target, new ItemsPageCursor(paging.Limit, (int)nextOffset, null)),
                rel: RelationTypes.Next,
                type: target.Format.OutputFormat,
                title: "Next page"));
        }
        else if (paging.ContinuesWithCursor)
        {
            links.Add(Link.Create(
                href: BuildPagedUrl(target, new ItemsPageCursor(paging.Limit, null, paging.NextCursor!.Value)),
                rel: RelationTypes.Next,
                type: target.Format.OutputFormat,
                title: "Next page"));
        }
    }

    private static string BuildPagedUrl(ItemsLinkTarget target, ItemsPageCursor paging)
    {
        var query = CopyNonPagingQueryParameters(target.Request.Query);
        query["limit"] = paging.Limit.ToString(CultureInfo.InvariantCulture);
        if (paging.Offset is { } offset)
        {
            query["offset"] = offset.ToString(CultureInfo.InvariantCulture);
        }
        else if (paging.Cursor is { } cursor)
        {
            query[CursorQueryParameter] = cursor.ToString(CultureInfo.InvariantCulture);
        }

        if (ResolveFormatQueryValue(target.Format.OutputFormat) is { } formatValue)
        {
            query["f"] = formatValue;
        }

        return QueryHelpers.AddQueryString(target.Format.BasePath, query);
    }

    private static Dictionary<string, StringValues> CopyNonPagingQueryParameters(IQueryCollection requestQuery)
    {
        var query = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in requestQuery)
        {
            if (string.Equals(key, "offset", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, CursorQueryParameter, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "limit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "f", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(value))
            {
                query[key] = value;
            }
        }

        return query;
    }

    private static string? ResolveFormatQueryValue(string outputFormat) => outputFormat switch
    {
        var format when string.Equals(format, MediaTypes.Json, StringComparison.OrdinalIgnoreCase) => "json",
        var format when string.Equals(format, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase) => "geojson",
        var format when string.Equals(format, MediaTypes.Html, StringComparison.OrdinalIgnoreCase) => "html",
        var format when string.Equals(format, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) => "gml",
        var format when string.Equals(format, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase) => "csv",
        _ => null
    };

    private static ImmutableArray<Link> BuildResponseItemsLinks(
        HttpContext httpContext,
        ItemsLinkTarget target,
        ItemsPagingState paging)
    {
        SignalOffsetCap(httpContext.Response, paging);
        return BuildItemsLinks(target, paging);
    }

    private static void BuildGmlPagingLinks(
        HttpContext httpContext,
        ItemsLinkTarget target,
        ItemsPagingState paging)
    {
        SignalOffsetCap(httpContext.Response, paging);
        AppendLinkHeaders(httpContext, BuildItemsLinks(target, paging));
    }
}
