// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;

namespace Honua.Server.Features.Console.Services;

internal sealed class ProjectedConsoleContentStore(
    IAuthoredConsoleContent authoredContent,
    PublishedConsoleContent publishedContent) : IConsoleContentStore
{
    public async Task<ConsoleContentListResult> ListAsync(ConsoleContentQuery query, CancellationToken cancellationToken = default)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        var authored = await authoredContent.SnapshotItemsAsync(cancellationToken).ConfigureAwait(false);
        var items = published.Items.Values.Concat(authored.Where(item => !published.OwnedIds.Contains(item.Id)));
        return ConsoleContentSelection.Page(items, query);
    }

    public async Task<ConsoleContentItem?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        return published.OwnedIds.Contains(id)
            ? published.Items.GetValueOrDefault(id)
            : await authoredContent.GetAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConsoleContentItem> CreateAsync(ConsoleContentItem item, CancellationToken cancellationToken = default)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (published.OwnedIds.Contains(item.Id))
        {
            throw ConsoleContentIdConflictException.PublishedMetadata();
        }
        return await authoredContent.CreateAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConsoleContentItem?> UpdateAsync(ConsoleContentItem item, CancellationToken cancellationToken = default)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        return published.OwnedIds.Contains(item.Id)
            ? null
            : await authoredContent.UpdateAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConsoleContentItem?> PatchAsync(string id, ConsoleContentItemPatch patch, CancellationToken cancellationToken = default)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        return published.OwnedIds.Contains(id)
            ? null
            : await authoredContent.PatchAsync(id, patch, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        return !published.OwnedIds.Contains(id) && await authoredContent.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string id, long expectedGeneration, CancellationToken cancellationToken = default)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        return !published.OwnedIds.Contains(id)
            && await authoredContent.DeleteAsync(id, expectedGeneration, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ConsoleContentItem>> GetProvenanceChainAsync(
        string id, int maxDepth, CancellationToken cancellationToken = default)
    {
        var all = await LoadMergedItemsAsync(cancellationToken).ConfigureAwait(false);
        return all.TryGetValue(id, out var root) ? WalkProvenance(all, root, Math.Max(0, maxDepth)) : [];
    }

    private async Task<Dictionary<string, ConsoleContentItem>> LoadMergedItemsAsync(CancellationToken cancellationToken)
    {
        var published = await publishedContent.ReadAsync(cancellationToken).ConfigureAwait(false);
        var authored = await authoredContent.SnapshotItemsAsync(cancellationToken).ConfigureAwait(false);
        var all = new Dictionary<string, ConsoleContentItem>(StringComparer.Ordinal);
        foreach (var item in authored)
        {
            all[item.Id] = item;
        }
        foreach (var pair in published.Items)
        {
            all[pair.Key] = pair.Value;
        }

        return all;
    }

    private static List<ConsoleContentItem> WalkProvenance(
        Dictionary<string, ConsoleContentItem> all,
        ConsoleContentItem root,
        int maxDepth)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var chain = new List<ConsoleContentItem> { root };
        var frontier = new Queue<(ConsoleContentItem Item, int Depth)>();
        frontier.Enqueue((root, 0));

        while (frontier.Count > 0)
        {
            var (current, depth) = frontier.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            foreach (var reference in current.Provenance)
            {
                if (reference is null || string.IsNullOrWhiteSpace(reference.ItemId) || !visited.Add(reference.ItemId))
                {
                    continue;
                }

                if (all.TryGetValue(reference.ItemId, out var dependency))
                {
                    chain.Add(dependency);
                    frontier.Enqueue((dependency, depth + 1));
                }
            }
        }

        return chain;
    }
}
