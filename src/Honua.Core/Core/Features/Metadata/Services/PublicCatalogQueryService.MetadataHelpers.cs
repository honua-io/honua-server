// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Portal.Domain;

namespace Honua.Core.Features.Metadata.Services;

public sealed partial class PublicCatalogQueryService
{
    private static void TrackFolderService(
        Dictionary<string, List<PublicCatalogItem>> servicesByFolder,
        PublicCatalogItem serviceItem)
    {
        if (string.IsNullOrWhiteSpace(serviceItem.FolderId))
        {
            return;
        }

        if (!servicesByFolder.TryGetValue(serviceItem.FolderId, out var bucket))
        {
            bucket = [];
            servicesByFolder[serviceItem.FolderId] = bucket;
        }

        bucket.Add(serviceItem);
    }

    private static void AppendVisibleFolders(
        PublicCatalogSearchRequest request,
        Dictionary<string, List<PublicCatalogItem>> servicesByFolder,
        List<PublicCatalogItem> items)
    {
        foreach (var folder in request.Snapshot.Graph.Folders)
        {
            if (folder.Deleted
                || !MetadataV2TenantVisibility.IsVisibleToTenant(folder.Metadata.Tenant, request.TenantId)
                || !servicesByFolder.TryGetValue(folder.Metadata.Id, out var services)
                || services.Count == 0)
            {
                continue;
            }

            items.Add(BuildFolderItem(folder, services));
        }
    }

    private static PublicCatalogItem BuildFolderItem(
        MetadataV2Folder folder,
        List<PublicCatalogItem> services)
    {
        return new PublicCatalogItem
        {
            Id = folder.Metadata.Id,
            Kind = PublicCatalogItemKinds.Folder,
            Name = folder.Metadata.Name,
            Title = FirstNonBlank(folder.Metadata.Title, folder.Metadata.Name, folder.Metadata.Id),
            Description = folder.Metadata.Description,
            Owner = PublishedMetadataProjection.ResolveOwner(folder.Metadata),
            Access = BroadestAccessTier(services),
            CreatedAt = folder.Metadata.CreatedAt,
            UpdatedAt = folder.Metadata.UpdatedAt,
            FolderId = folder.Metadata.Id,
            FolderPath = folder.Metadata.Name,
            Tags = CollectTags(folder.Metadata, null, folder.Metadata.Keywords),
            Extent = MergeBboxes(services.Select(static s => s.Extent)),
            TemporalExtent = MergeTemporalRanges(services.Select(static s => s.TemporalExtent)),
            Protocols = services
                .SelectMany(static s => s.Protocols)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            ServiceCount = services.Count,
        };
    }

    private static bool IsTenantVisiblePublication(
        PublicCatalogSearchRequest request,
        MetadataV2Layer publication,
        MetadataV2Service service)
    {
        var resource = request.Snapshot.ResolveResource(publication);
        return MetadataV2TenantVisibility.IsVisibleToTenant(publication.Metadata.Tenant, request.TenantId)
            && MetadataV2TenantVisibility.IsVisibleToTenant(resource?.Metadata.Tenant, request.TenantId)
            && MetadataV2TenantVisibility.IsVisibleToTenant(service.Metadata.Tenant, request.TenantId);
    }

    private static string BroadestAccessTier(IReadOnlyList<PublicCatalogItem> services)
    {
        if (services.Any(static s => string.Equals(s.Access, PortalAccessLevels.Public, StringComparison.OrdinalIgnoreCase)))
        {
            return PortalAccessLevels.Public;
        }

        if (services.Any(static s => string.Equals(s.Access, PortalAccessLevels.Org, StringComparison.OrdinalIgnoreCase)))
        {
            return PortalAccessLevels.Org;
        }

        return PortalAccessLevels.Private;
    }

    private static List<string> CollectTags(
        MetadataV2ObjectMetadata primary,
        MetadataV2ObjectMetadata? secondary,
        IReadOnlyList<string>? keywords)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        AppendNormalizedTags(result, seen, primary.Tags);
        AppendNormalizedTags(result, seen, primary.Keywords);
        if (secondary is not null)
        {
            AppendNormalizedTags(result, seen, secondary.Tags);
            AppendNormalizedTags(result, seen, secondary.Keywords);
        }

        if (keywords is not null)
        {
            AppendNormalizedTags(result, seen, keywords);
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private static void AppendNormalizedTags(
        List<string> target,
        HashSet<string> seen,
        IReadOnlyList<string> source)
    {
        foreach (var raw in source)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (seen.Add(trimmed))
            {
                target.Add(trimmed);
            }
        }
    }

    private static PublicCatalogBbox? ToBbox(MetadataV2Bbox? bbox)
        => bbox is null
            ? null
            : new PublicCatalogBbox
            {
                MinX = bbox.West,
                MinY = bbox.South,
                MaxX = bbox.East,
                MaxY = bbox.North,
            };

    private static PublicCatalogTemporalRange? ToTemporalRange(MetadataV2TimeRange? range)
        => range is null || (range.Start is null && range.End is null)
            ? null
            : new PublicCatalogTemporalRange(range.Start, range.End);

    private static PublicCatalogBbox? MergeBboxes(IEnumerable<PublicCatalogBbox?> boxes)
    {
        PublicCatalogBbox? merged = null;
        foreach (var box in boxes)
        {
            if (box is null)
            {
                continue;
            }

            merged = merged is null
                ? box
                : new PublicCatalogBbox
                {
                    MinX = Math.Min(merged.MinX, box.MinX),
                    MinY = Math.Min(merged.MinY, box.MinY),
                    MaxX = Math.Max(merged.MaxX, box.MaxX),
                    MaxY = Math.Max(merged.MaxY, box.MaxY),
                };
        }

        return merged;
    }

    private static PublicCatalogTemporalRange? MergeTemporalRanges(IEnumerable<PublicCatalogTemporalRange?> ranges)
    {
        DateTimeOffset? minStart = null;
        DateTimeOffset? maxEnd = null;
        var hasRange = false;

        foreach (var range in ranges)
        {
            if (range is null)
            {
                continue;
            }

            hasRange = true;
            if (range.Start is { } start && (minStart is null || start < minStart.Value))
            {
                minStart = start;
            }

            if (range.End is { } end && (maxEnd is null || end > maxEnd.Value))
            {
                maxEnd = end;
            }
        }

        return hasRange ? new PublicCatalogTemporalRange(minStart, maxEnd) : null;
    }

    private static string FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }
}
