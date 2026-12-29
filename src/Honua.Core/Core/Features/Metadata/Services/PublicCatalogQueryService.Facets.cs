// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain;

namespace Honua.Core.Features.Metadata.Services;

public sealed partial class PublicCatalogQueryService
{
    private sealed class FacetCounts
    {
        public Dictionary<string, int> Types { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Protocols { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Owners { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Record(PublicCatalogItem item)
        {
            IncrementBucket(Types, item.Kind);
            IncrementBucket(Owners, item.Owner);
            if (!string.IsNullOrWhiteSpace(item.FolderPath))
            {
                IncrementBucket(Folders, item.FolderPath);
            }

            foreach (var protocol in item.Protocols)
            {
                IncrementBucket(Protocols, protocol);
            }

            foreach (var tag in item.Tags)
            {
                IncrementBucket(Tags, tag);
            }
        }

        public PublicCatalogFacets ToFacets() => new()
        {
            Types = ToSortedBuckets(Types),
            Protocols = ToSortedBuckets(Protocols),
            Folders = ToSortedBuckets(Folders),
            Tags = ToSortedBuckets(Tags),
            Owners = ToSortedBuckets(Owners),
        };
    }

    private static PublicCatalogFacets BuildFacets(PublicCatalogItem[] visibleMatchedItems)
    {
        if (visibleMatchedItems.Length == 0)
        {
            return PublicCatalogFacets.Empty;
        }

        var counts = new FacetCounts();
        foreach (var item in visibleMatchedItems)
        {
            counts.Record(item);
        }

        return counts.ToFacets();
    }

    private static void IncrementBucket(Dictionary<string, int> counts, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        counts[value] = counts.TryGetValue(value, out var current) ? current + 1 : 1;
    }

    private static PublicCatalogFacetBucket[] ToSortedBuckets(Dictionary<string, int> counts)
        => counts
            .OrderByDescending(static pair => pair.Value)
            .ThenBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static pair => new PublicCatalogFacetBucket(pair.Key, pair.Value))
            .ToArray();
}
