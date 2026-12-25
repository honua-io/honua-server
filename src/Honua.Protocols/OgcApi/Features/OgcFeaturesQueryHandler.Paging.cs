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

    private static bool CanUseKeysetCursor(
        MetadataV2Object resource, MetadataV2StorageBinding? storageBinding, string? sortby)
        => string.IsNullOrWhiteSpace(sortby)
            && resource.FindPrimaryIdField() is { Type: MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger } idField
            && (storageBinding is null || FeatureStorageMapping.FromMetadata(resource, storageBinding).IsKeyedBy(idField));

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

    // A CSV page carries no next link, so the header is the only sign that offset paging ends here.
    private void SignalCsvOffsetCap(HttpResponse response, FeatureQuery query, long? cursor)
        => SignalOffsetCap(response, new ItemsPagingState
        {
            Limit = query.Limit ?? 0,
            Offset = query.Offset ?? 0,
            MaxOffset = _maxOffset,
            HasMoreResults = true,
            AfterCursor = cursor
        });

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
        const int maxPageLinks = 2;
        const int queryablesLinks = 1;
        var formats = OgcFeaturesUtilities.FeatureFormats;
        var links = ImmutableArray.CreateBuilder<Link>(formats.Length + maxPageLinks + queryablesLinks);
        new OgcFormatLinks(target.Request, target.Format.BasePath, target.Format.OutputFormat).AppendTo(links, formats, "Items");
        AddItemsPagingLinks(links, target, paging);

        // Streams resolve the public URL when emitting their final links.
        var baseUrl = target.BaseUrl ?? BaseUrlResolver.GetBaseUrl(target.Request);
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(target.CollectionId)}/queryables",
            rel: RelationTypes.Queryables,
            type: MediaTypes.SchemaJson,
            title: "Queryables schema"));

        return links.DrainToImmutable();
    }

    private static void AddItemsPagingLinks(
        ImmutableArray<Link>.Builder links,
        ItemsLinkTarget target,
        ItemsPagingState paging)
    {
        var pages = new OgcItemsPageLinks(target.Request.Query, target.Format.BasePath, target.Format.OutputFormat);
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

    private static void BuildGmlPagingLinks(
        HttpContext httpContext,
        ItemsLinkTarget target,
        ItemsPagingState paging)
    {
        SignalOffsetCap(httpContext.Response, paging);
        AppendLinkHeaders(httpContext, BuildItemsLinks(target, paging));
    }
}
