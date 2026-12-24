// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;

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
        ItemsLinkFormat Format)
    {
        public string? BaseUrl { get; init; }
    }

    private readonly record struct CursorParseResult(long? Cursor, string? Error)
    {
        public bool IsValid => Error is null;
    }

    private readonly record struct ItemsLastRowSource
    {
        public PagedQueryResult<RawGeoServicesFeature>? RawPoints { get; init; }
        public PagedQueryResult<RawGeoJsonFeature>? RawGeoJson { get; init; }
        public PagedQueryResult<EncodedGeoJsonFeature>? PagedEncoded { get; init; }
        public PagedQueryResult<Feature>? PagedFeatures { get; init; }
        public QueryResult<EncodedGeoJsonFeature>? Encoded { get; init; }
        public QueryResult<Feature>? Features { get; init; }
        public QueryResult<GmlFeature>? Gml { get; init; }
    }

    private static ItemsCursorKey? ResolveCursorKey(MetadataV2Object resource, string? sortby, MetadataV2StorageBinding? binding)
        => string.IsNullOrWhiteSpace(sortby) ? ItemsCursorKey.For(resource, binding) : null;

    private static UnifiedQuery OrderForCursor(UnifiedQuery query, long? cursor, MetadataV2Object resource)
        => cursor.HasValue && resource.FindPrimaryIdField() is { } idField
            ? query with { OrderBy = [new OrderByClause(idField.Name, ascending: true, idField.Type)] }
            : query;

    private static bool IsExactEmptyPage(IFeatureReader reader, FeatureQuery query, QueryResult<Feature> page)
        => page is { TotalCount: 0, HasMoreResults: false, Items.IsEmpty: true } &&
            reader is ICountedFeatureStreamReader counted && counted.ReturnsExactEmptyPageTotal(query);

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

    private static long? ResolveNextCursor(ItemsCursorKey key, in ItemsLastRowSource source)
    {
        if (source.RawPoints is { Items.Length: > 0 } rp) return key.Of(rp.Items[^1]);
        if (source.RawGeoJson is { Items.Length: > 0 } rg) return key.Of(rg.Items[^1]);
        if (source.PagedEncoded is { Items.Length: > 0 } pe) return key.Of(pe.Items[^1]);
        if (source.PagedFeatures is { Items.Length: > 0 } pf) return key.Of(pf.Items[^1]);
        if (source.Encoded is { Items.Length: > 0 } e) return key.Of(e.Items[^1]);
        if (source.Features is { Items.Length: > 0 } f) return key.Of(f.Items[^1]);
        if (source.Gml is { Items.Length: > 0 } g) return key.Of(g.Items[^1]);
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
        // Streams resolve the public URL when emitting their final links.
        var baseUrl = target.BaseUrl ?? BaseUrlResolver.GetBaseUrl(target.Request);
        var queryables = Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(target.CollectionId)}/queryables",
            rel: RelationTypes.Queryables,
            type: MediaTypes.SchemaJson,
            title: "Queryables schema");
        if (target.Request.HttpContext.Features.Get<AdHocQueryAddress>() is not { } address)
        {
            return [.. BuildPageLinks(target, target.Request.Query, paging), queryables];
        }

        // The body holds the filter, so each page and format is another POST of the same body.
        var queryTarget = target with { Format = target.Format with { BasePath = baseUrl + FeaturesEndpoints.AdHocQueryPath } };
        return [.. BuildPageLinks(queryTarget, address.Parameters, paging)
            .Select(link => link with { Method = HttpMethods.Post }), queryables];
    }

    private static ImmutableArray<Link> BuildPageLinks(
        ItemsLinkTarget target, IQueryCollection parameters, ItemsPagingState paging)
    {
        const int maxPageLinks = 2;
        var formats = OgcFeaturesUtilities.FeatureFormats;
        var links = ImmutableArray.CreateBuilder<Link>(formats.Length + maxPageLinks);
        new OgcFormatLinks(target.Request, target.Format.BasePath, target.Format.OutputFormat) { Parameters = parameters }
            .AppendTo(links, formats, "Items");
        AddItemsPagingLinks(links, new OgcItemsPageLinks(parameters, target.Format.BasePath, target.Format.OutputFormat), paging);

        return links.DrainToImmutable();
    }

    private static void AddItemsPagingLinks(
        ImmutableArray<Link>.Builder links,
        OgcItemsPageLinks pages,
        ItemsPagingState paging)
    {
        if (!paging.AfterCursor.HasValue)
        {
            var nextOffset = (long)paging.Offset + paging.Limit;
            int? previous = paging.Offset > 0 ? Math.Max(0, paging.Offset - paging.Limit) : null;
            int? next = paging.HasMoreResults && nextOffset <= paging.MaxOffset ? (int)nextOffset : null;
            if (previous.HasValue || next.HasValue)
            {
                pages.AppendTo(links, paging.Limit, (previous, next));
            }
        }

        if (paging.ContinuesWithCursor)
        {
            pages.AppendCursor(links, paging.Limit, paging.NextCursor!.Value);
        }
    }

    private static ImmutableArray<Link> BuildResponseItemsLinks(
        HttpContext httpContext,
        ItemsLinkTarget target,
        ItemsPagingState paging)
    {
        SignalOffsetCap(httpContext.Response, paging);
        return BuildItemsLinks(target, paging);
    }

    private static void AppendItemsLinkHeaders(
        HttpContext httpContext,
        ItemsLinkTarget target,
        ItemsPagingState paging)
    {
        SignalOffsetCap(httpContext.Response, paging);
        AppendLinkHeaders(httpContext, BuildItemsLinks(target, paging));
    }
}
