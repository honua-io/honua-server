// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Services;

public sealed partial class PublicCatalogQueryService(PublishedMetadataProjection projection)
{
    public PublicCatalogSearchResponse Search(PublicCatalogSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (IsClosedForCaller(request.AccessMode, request.Principal))
        {
            return new PublicCatalogSearchResponse
            {
                IsCatalogClosed = true,
                Limit = request.Query.Limit,
            };
        }

        var visibleItems = ProjectVisibleCatalog(request);
        var filtered = ApplyFilters(visibleItems, request.Query);
        var facets = BuildFacets(filtered);
        var sorted = SortItems(filtered, request.Query.Sort);

        var offset = request.Query.Cursor?.Offset ?? 0;
        var limit = request.Query.Limit;
        var page = sorted.Skip(offset).Take(limit).ToArray();
        var nextOffset = offset + page.Length;
        var nextCursor = nextOffset < sorted.Length
            ? PublicCatalogQueryParser.FormatContinuationToken(nextOffset)
            : null;

        return new PublicCatalogSearchResponse
        {
            Items = page,
            TotalMatched = sorted.Length,
            Limit = limit,
            NextCursor = nextCursor,
            Facets = facets,
        };
    }

    public PublicCatalogServiceDetailResponse GetServiceDetail(PublicCatalogServiceDetailRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (IsClosedForCaller(request.AccessMode, request.Principal))
        {
            return new PublicCatalogServiceDetailResponse { IsCatalogClosed = true };
        }

        if (string.IsNullOrWhiteSpace(request.ServiceId))
        {
            return new PublicCatalogServiceDetailResponse();
        }

        var candidate = FindService(request.Snapshot, request.ServiceId.Trim(), request.TenantId);
        if (candidate is null)
        {
            return new PublicCatalogServiceDetailResponse();
        }

        var searchRequest = new PublicCatalogSearchRequest
        {
            Snapshot = request.Snapshot,
            Principal = request.Principal,
            BaseUrl = request.BaseUrl,
            Query = new PublicCatalogQuery(),
            TenantId = request.TenantId,
            EnabledServerProtocols = request.EnabledServerProtocols,
            AccessMode = request.AccessMode,
        };
        var projected = ProjectServiceEntry(searchRequest, candidate);
        return new PublicCatalogServiceDetailResponse { Service = projected?.ServiceItem };
    }

    private static bool IsClosedForCaller(
        PublicCatalogAccessMode accessMode,
        System.Security.Claims.ClaimsPrincipal principal)
        => accessMode == PublicCatalogAccessMode.ClosedForAnonymous
            && principal.Identity?.IsAuthenticated != true;

    private static MetadataV2Service? FindService(
        MetadataV2GraphSnapshot snapshot,
        string identifier,
        string? tenantId)
    {
        foreach (var service in snapshot.Graph.Services)
        {
            if (!MetadataV2TenantVisibility.IsVisibleToTenant(service.Metadata.Tenant, tenantId))
            {
                continue;
            }

            if (string.Equals(service.Metadata.Id, identifier, StringComparison.Ordinal)
                || string.Equals(service.EffectivePublicName, identifier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(service.Metadata.Name, identifier, StringComparison.OrdinalIgnoreCase))
            {
                return service;
            }
        }

        return null;
    }

    private static PublicCatalogItem[] ApplyFilters(
        List<PublicCatalogItem> items,
        PublicCatalogQuery query)
    {
        var matched = new List<PublicCatalogItem>(items.Count);
        foreach (var item in items)
        {
            if (MatchesAllFilters(item, query))
            {
                matched.Add(item);
            }
        }

        return matched.ToArray();
    }

    private static bool MatchesAllFilters(PublicCatalogItem item, PublicCatalogQuery query)
        => MatchesText(item, query.Text)
            && MatchesTypes(item, query.Types)
            && MatchesProtocols(item, query.Protocols)
            && MatchesFolders(item, query.Folders)
            && MatchesTags(item, query.Tags)
            && MatchesOwners(item, query.Owners)
            && MatchesBbox(item, query.Bbox)
            && MatchesDatetime(item, query.Datetime);

    private static bool MatchesText(PublicCatalogItem item, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        return ContainsIgnoreCase(item.Title, text)
            || ContainsIgnoreCase(item.Name, text)
            || ContainsIgnoreCase(item.PublicName, text)
            || ContainsIgnoreCase(item.Description, text)
            || ContainsIgnoreCase(item.Owner, text)
            || ContainsIgnoreCase(item.FolderPath, text)
            || item.Tags.Any(tag => ContainsIgnoreCase(tag, text))
            || (item.Layers is not null && item.Layers.Any(layer =>
                ContainsIgnoreCase(layer.Title, text) || ContainsIgnoreCase(layer.Name, text)));
    }

    private static bool MatchesTypes(PublicCatalogItem item, IReadOnlyList<string> types)
        => types.Count == 0 || types.Contains(item.Kind, StringComparer.OrdinalIgnoreCase);

    private static bool MatchesProtocols(PublicCatalogItem item, IReadOnlyList<string> protocols)
        => protocols.Count == 0
            || item.Protocols.Any(protocol => protocols.Contains(protocol, StringComparer.OrdinalIgnoreCase));

    private static bool MatchesFolders(PublicCatalogItem item, IReadOnlyList<string> folders)
        => folders.Count == 0
            || folders.Any(folder =>
                string.Equals(item.FolderId, folder, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.FolderPath, folder, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(item.Kind, PublicCatalogItemKinds.Folder, StringComparison.Ordinal)
                    && (string.Equals(item.Id, folder, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(item.Name, folder, StringComparison.OrdinalIgnoreCase))));

    private static bool MatchesTags(PublicCatalogItem item, IReadOnlyList<string> tags)
        => tags.Count == 0
            || item.Tags.Any(tag => tags.Contains(tag, StringComparer.OrdinalIgnoreCase));

    private static bool MatchesOwners(PublicCatalogItem item, IReadOnlyList<string> owners)
        => owners.Count == 0 || owners.Contains(item.Owner, StringComparer.OrdinalIgnoreCase);

    private static bool MatchesBbox(PublicCatalogItem item, PublicCatalogBbox? bbox)
        => bbox is null || (item.Extent is not null && item.Extent.Intersects(bbox));

    private static bool MatchesDatetime(PublicCatalogItem item, PublicCatalogTemporalRange? datetime)
        => datetime is null || (item.TemporalExtent is not null && item.TemporalExtent.Intersects(datetime));

    private static bool ContainsIgnoreCase(string? source, string needle)
        => !string.IsNullOrEmpty(source) && source.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static PublicCatalogItem[] SortItems(PublicCatalogItem[] items, PublicCatalogSortOrder sort)
    {
        IEnumerable<PublicCatalogItem> ordered = sort switch
        {
            PublicCatalogSortOrder.TitleDesc => items
                .OrderByDescending(static item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.Kind, StringComparer.Ordinal)
                .ThenBy(static item => item.Id, StringComparer.Ordinal),
            PublicCatalogSortOrder.UpdatedDesc => items
                .OrderByDescending(static item => item.UpdatedAt ?? item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(static item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.Id, StringComparer.Ordinal),
            PublicCatalogSortOrder.CreatedDesc => items
                .OrderByDescending(static item => item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(static item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.Id, StringComparer.Ordinal),
            _ => items
                .OrderBy(static item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.Kind, StringComparer.Ordinal)
                .ThenBy(static item => item.Id, StringComparer.Ordinal),
        };
        return ordered.ToArray();
    }
}
