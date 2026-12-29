// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;

namespace Honua.Server.Features.Console.Services;

internal sealed class ConsoleDependencyClosureValidator(
    ProjectedConsoleContentStore contentStore,
    IConsoleShareStore shareStore,
    ILogger<ConsoleDependencyClosureValidator> logger) : IConsoleDependencyClosureValidator
{
    public async Task<IReadOnlyList<ConsoleShareDependencyConflict>> ValidateAsync(
        string itemId,
        ConsoleShareAccessTier targetTier,
        int maxDepth,
        CancellationToken cancellationToken = default)
    {
        // Private sharing exposes nothing beyond membership scope, so the closure
        // is always compatible — short-circuit before touching the store.
        if (targetTier == ConsoleShareAccessTier.Private)
        {
            return Array.Empty<ConsoleShareDependencyConflict>();
        }

        var root = await contentStore.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return Array.Empty<ConsoleShareDependencyConflict>();
        }

        var cap = Math.Max(1, maxDepth);
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var conflicts = new List<ConsoleShareDependencyConflict>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var reportedDepthCaps = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new Queue<(ConsoleContentItem Item, int Depth)>();
        frontier.Enqueue((root, 0));

        while (frontier.Count > 0)
        {
            var (current, depth) = frontier.Dequeue();
            if (depth >= cap)
            {
                AddDepthCapConflict(current, (itemId, cap), (conflicts, reportedDepthCaps));
                continue;
            }

            foreach (var reference in current.Provenance)
            {
                if (reference is null || string.IsNullOrWhiteSpace(reference.ItemId) || !visited.Add(reference.ItemId))
                {
                    continue;
                }

                var dependency = await contentStore.GetAsync(reference.ItemId, cancellationToken).ConfigureAwait(false);
                if (dependency is null)
                {
                    continue;
                }

                var dependencyState = await shareStore.GetAsync(dependency.Id, cancellationToken).ConfigureAwait(false);
                if (!IsCompatible(dependency, dependencyState, targetTier, out var reason) && reported.Add(dependency.Id))
                {
                    conflicts.Add(new ConsoleShareDependencyConflict
                    {
                        ItemId = dependency.Id,
                        ItemType = dependency.ItemType,
                        ItemName = dependency.Name,
                        BlockingReason = reason,
                    });
                }

                frontier.Enqueue((dependency, depth + 1));
            }
        }

        return conflicts;
    }

    private void AddDepthCapConflict(
        ConsoleContentItem current,
        (string ItemId, int Cap) limit,
        (List<ConsoleShareDependencyConflict> Conflicts, HashSet<string> Reported) state)
    {
        if (current.Provenance.Count == 0 || !state.Reported.Add(current.Id))
        {
            return;
        }

        ConsoleShareEndpointsLog.DependencyClosureDepthCapped(logger, limit.ItemId, limit.Cap);
        state.Conflicts.Add(new ConsoleShareDependencyConflict
        {
            ItemId = current.Id,
            ItemType = current.ItemType,
            ItemName = current.Name,
            BlockingReason = $"dependency closure exceeds maximum depth of {limit.Cap}; remaining dependencies cannot be verified",
        });
    }

    private static bool IsCompatible(
        ConsoleContentItem dependency,
        ConsoleShareState? dependencyState,
        ConsoleShareAccessTier targetTier,
        out string blockingReason)
    {
        var effectiveTier = ConsoleShareMapper.ResolveEffectiveTier(dependencyState, dependency);

        switch (targetTier)
        {
            case ConsoleShareAccessTier.PublicIndexed:
                if (effectiveTier == ConsoleShareAccessTier.PublicIndexed)
                {
                    blockingReason = string.Empty;
                    return true;
                }
                blockingReason = $"dependency effective share tier is '{TierName(effectiveTier)}'; public-indexed sharing requires public-indexed dependencies";
                return false;

            case ConsoleShareAccessTier.PublicLink:
                if (effectiveTier is ConsoleShareAccessTier.PublicLink or ConsoleShareAccessTier.PublicIndexed)
                {
                    blockingReason = string.Empty;
                    return true;
                }
                blockingReason = $"dependency effective share tier is '{TierName(effectiveTier)}' and it has no public-link access";
                return false;

            case ConsoleShareAccessTier.Organization:
                if (effectiveTier is ConsoleShareAccessTier.Organization
                    or ConsoleShareAccessTier.PublicLink
                    or ConsoleShareAccessTier.PublicIndexed)
                {
                    blockingReason = string.Empty;
                    return true;
                }
                blockingReason = $"dependency effective share tier is '{TierName(effectiveTier)}'; organization sharing requires organization or public dependencies";
                return false;

            default:
                blockingReason = string.Empty;
                return true;
        }
    }

    private static string TierName(ConsoleShareAccessTier tier) => tier switch
    {
        ConsoleShareAccessTier.Private => "private",
        ConsoleShareAccessTier.Organization => "organization",
        ConsoleShareAccessTier.PublicLink => "public-link",
        ConsoleShareAccessTier.PublicIndexed => "public-indexed",
        _ => "unknown",
    };
}
