// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal static class CatalogSearchService
{
    internal static CatalogSearchResponse Execute(
        MetadataV2GraphSnapshot snapshot,
        CatalogSearchQuery query,
        CatalogSearchScope scope)
    {
        var folders = query.Groups.HasFlag(CatalogSearchGroups.Folders)
            ? SearchFolders(snapshot, query, scope.TenantId)
            : EmptyGroup<CatalogFolderSearchItem>();
        var services = query.Groups.HasFlag(CatalogSearchGroups.Services)
            ? SearchServices(snapshot, query, scope.TenantId)
            : EmptyGroup<CatalogServiceSearchItem>();
        var layers = query.Groups.HasFlag(CatalogSearchGroups.Layers)
            ? SearchLayers(snapshot, query, scope.TenantId)
            : EmptyGroup<CatalogLayerSearchItem>();
        var styles = query.Groups.HasFlag(CatalogSearchGroups.Styles)
            ? SearchStyles(snapshot, query, scope.TenantId)
            : EmptyGroup<CatalogStyleSearchItem>();

        var nextOffset = query.Offset + query.Limit;
        var hasMore = folders.HasMore || services.HasMore || layers.HasMore || styles.HasMore;
        return new CatalogSearchResponse
        {
            Query = query.Text,
            FolderId = string.IsNullOrEmpty(query.FolderId) ? null : query.FolderId,
            Environment = query.Environment,
            Limit = query.Limit,
            NextCursor = hasMore ? CatalogSearchQueryParser.EncodeCursor(nextOffset) : null,
            TotalCount = folders.Total + services.Total + layers.Total + styles.Total,
            Folders = folders,
            Services = services,
            Layers = layers,
            Styles = styles,
        };
    }

    private static CatalogSearchGroup<CatalogFolderSearchItem> SearchFolders(
        MetadataV2GraphSnapshot snapshot,
        CatalogSearchQuery query,
        string? tenantId)
    {
        var items = snapshot.Graph.Folders
            .Where(folder => !folder.Deleted
                && IsInScope(folder.Metadata, query.Environment, tenantId)
                && MatchesFolderFilter(folder.Metadata.Id, query.FolderId)
                && MatchesText(query.Text, folder.Metadata))
            .Select(folder => new CatalogFolderSearchItem
            {
                Id = folder.Metadata.Id,
                Name = folder.Metadata.Name,
                Title = folder.Metadata.Title,
                Target = $"/admin/folders/{Uri.EscapeDataString(folder.Metadata.Id)}",
            })
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        return Page(items, query);
    }

    private static CatalogSearchGroup<CatalogServiceSearchItem> SearchServices(
        MetadataV2GraphSnapshot snapshot,
        CatalogSearchQuery query,
        string? tenantId)
    {
        var items = VisibleServices(snapshot, query, tenantId)
            .GroupBy(service => service.Metadata.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => BuildServiceItem(snapshot, group))
            .Where(item => MatchesText(query.Text, item.Name, item.PublicName, item.Title))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        return Page(items, query);
    }

    private static CatalogServiceSearchItem BuildServiceItem(
        MetadataV2GraphSnapshot snapshot,
        IGrouping<string, MetadataV2Service> group)
    {
        var representative = group.First();
        var protocols = group.SelectMany(service => service.Protocols)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        return new CatalogServiceSearchItem
        {
            Id = representative.Metadata.Id,
            Name = representative.Metadata.Name,
            PublicName = representative.EffectivePublicName,
            Title = representative.Metadata.Title,
            FolderId = representative.FolderId,
            FolderName = MetadataV2ServicePaths.FolderName(snapshot.Graph, representative),
            Protocols = protocols,
            Target = $"/admin/services/{Uri.EscapeDataString(representative.Metadata.Name)}",
        };
    }

    private static CatalogSearchGroup<CatalogLayerSearchItem> SearchLayers(
        MetadataV2GraphSnapshot snapshot,
        CatalogSearchQuery query,
        string? tenantId)
    {
        var allowedServices = VisibleServices(snapshot, query, tenantId)
            .ToDictionary(service => service.Metadata.Id, StringComparer.Ordinal);
        var context = new LayerSearchContext
        {
            Snapshot = snapshot,
            AllowedServices = allowedServices,
            Query = query,
            TenantId = tenantId,
        };
        var items = snapshot.Graph.Publications
            .Select(publication => BuildLayerItem(publication, context))
            .Where(item => item is not null)
            .Select(item => item!)
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        return Page(items, query);
    }

    private sealed record LayerSearchContext
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }

        public required Dictionary<string, MetadataV2Service> AllowedServices { get; init; }

        public required CatalogSearchQuery Query { get; init; }

        public string? TenantId { get; init; }
    }

    private static CatalogLayerSearchItem? BuildLayerItem(
        MetadataV2Layer publication,
        LayerSearchContext context)
    {
        if (!context.AllowedServices.TryGetValue(publication.ServiceId, out var service))
        {
            return null;
        }

        var resource = context.Snapshot.ResolveResource(publication);
        if (resource is null
            || !IsInScope(publication.Metadata, context.Query.Environment, context.TenantId)
            || !MetadataV2TenantVisibility.IsVisibleToTenant(resource.Metadata.Tenant, context.TenantId))
        {
            return null;
        }

        var name = string.IsNullOrEmpty(publication.Metadata.Name) ? resource.Metadata.Name : publication.Metadata.Name;
        var title = publication.TitleOverride ?? publication.Metadata.Title ?? resource.Metadata.Title;
        if (!MatchesText(context.Query.Text, name, title, service.Metadata.Name))
        {
            return null;
        }

        var suffix = publication.LayerIndex is { } idx
            ? $"/layers/{idx.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        return new CatalogLayerSearchItem
        {
            Id = publication.Metadata.Id,
            Name = name,
            Title = title,
            ServiceName = service.Metadata.Name,
            FolderId = service.FolderId,
            LayerIndex = publication.LayerIndex,
            Target = $"/admin/services/{Uri.EscapeDataString(service.Metadata.Name)}{suffix}",
        };
    }

    private static CatalogSearchGroup<CatalogStyleSearchItem> SearchStyles(
        MetadataV2GraphSnapshot snapshot,
        CatalogSearchQuery query,
        string? tenantId)
    {
        var folderStyleIds = string.IsNullOrEmpty(query.FolderId)
            ? null
            : ResolveFolderStyleIds(snapshot, query, tenantId);
        var items = snapshot.Graph.Resources
            .Where(resource => resource.Type == MetadataV2ObjectType.Style
                && IsInScope(resource.Metadata, query.Environment, tenantId)
                && (folderStyleIds is null || folderStyleIds.Contains(resource.Metadata.Id))
                && MatchesText(query.Text, resource.Metadata.Name, resource.Style?.Title ?? resource.Metadata.Title))
            .Select(resource => new CatalogStyleSearchItem
            {
                Id = resource.Metadata.Id,
                Name = resource.Metadata.Name,
                Title = resource.Style?.Title ?? resource.Metadata.Title,
                Encodings = resource.Style?.Encodings
                    .Select(encoding => encoding.Encoding)
                    .Where(encoding => !string.IsNullOrWhiteSpace(encoding))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray() ?? [],
                Target = $"/ogc/styles/{Uri.EscapeDataString(resource.Metadata.Id)}",
            })
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        return Page(items, query);
    }

    private static HashSet<string> ResolveFolderStyleIds(
        MetadataV2GraphSnapshot snapshot,
        CatalogSearchQuery query,
        string? tenantId)
        => VisibleServices(snapshot, query, tenantId)
            .SelectMany(service => snapshot.Index.PublicationsByService[service.Metadata.Id])
            .Select(publication => snapshot.ResolveResource(publication))
            .Where(resource => resource is not null
                && MetadataV2TenantVisibility.IsVisibleToTenant(resource.Metadata.Tenant, tenantId))
            .SelectMany(resource => resource!.StyleResourceIds)
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<MetadataV2Service> VisibleServices(
        MetadataV2GraphSnapshot snapshot,
        CatalogSearchQuery query,
        string? tenantId)
    {
        var services = snapshot.Graph.Services
            .Where(service => IsInScope(service.Metadata, query.Environment, tenantId));
        if (string.IsNullOrEmpty(query.FolderId))
        {
            return services;
        }

        return query.FolderId == "root"
            ? services.Where(service => service.FolderId is null)
            : services.Where(service => string.Equals(service.FolderId, query.FolderId, StringComparison.Ordinal));
    }

    private static bool IsInScope(MetadataV2ObjectMetadata metadata, string? environment, string? tenantId)
        => MetadataV2TenantVisibility.IsVisibleToTenant(metadata.Tenant, tenantId)
            && (environment is null || string.Equals(metadata.Namespace, environment, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesFolderFilter(string folderId, string filter)
        => string.IsNullOrEmpty(filter)
            || (filter != "root" && string.Equals(folderId, filter, StringComparison.Ordinal));

    private static bool MatchesText(string? query, MetadataV2ObjectMetadata metadata)
        => MatchesText(query, metadata.Name, metadata.Title, metadata.Description);

    private static bool MatchesText(string? query, params string?[] candidates)
    {
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        return candidates.Any(candidate =>
            !string.IsNullOrEmpty(candidate) && candidate.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private static CatalogSearchGroup<TItem> Page<TItem>(IReadOnlyList<TItem> items, CatalogSearchQuery query)
    {
        var sliced = query.Offset >= items.Count
            ? []
            : items.Skip(query.Offset).Take(query.Limit).ToArray();
        var nextOffset = query.Offset + query.Limit;
        var hasRemaining = nextOffset < items.Count;
        var canContinue = hasRemaining && nextOffset <= CatalogSearchLimits.MaxOffset;
        return new CatalogSearchGroup<TItem>
        {
            Items = sliced,
            Total = items.Count,
            HasMore = canContinue,
            Truncated = hasRemaining && !canContinue,
            NextCursor = canContinue ? CatalogSearchQueryParser.EncodeCursor(nextOffset) : null,
        };
    }

    private static CatalogSearchGroup<TItem> EmptyGroup<TItem>() => new()
    {
        Items = [],
        Total = 0,
        HasMore = false,
    };
}
