// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;

namespace Honua.Core.Features.Studio.Services;

public sealed partial class InMemoryStudioPackageStore
{
    public Task<bool> DeleteContentItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_items.TryGetValue(itemId, out var target))
            {
                return Task.FromResult(false);
            }

            var references = FindReferencingItemsLocked(target);
            if (references.Count > 0)
            {
                throw new StudioContentItemInUseException(references);
            }

            RemoveItemStateLocked(itemId);
            return Task.FromResult(true);
        }
    }

    private void RemoveItemStateLocked(Guid itemId)
    {
        foreach (var draftId in _drafts.Values.Where(d => d.ItemId == itemId).Select(d => d.DraftId).ToArray())
        {
            _drafts.Remove(draftId);
            _draftRevisions.Remove(draftId);
        }

        if (_versionsByItem.TryGetValue(itemId, out var versions))
        {
            foreach (var version in versions)
            {
                _checkpointVersions.Remove(version.VersionId);
                _acknowledgedCheckpointVersions.Remove(version.VersionId);
            }

            _versionsByItem.Remove(itemId);
        }

        foreach (var reqId in _publicationRequests.Values.Where(r => r.ItemId == itemId).Select(r => r.RequestId).ToArray())
        {
            _publicationRequests.Remove(reqId);
        }

        foreach (var reqId in _rollbackRequests.Values.Where(r => r.ItemId == itemId).Select(r => r.RequestId).ToArray())
        {
            _rollbackRequests.Remove(reqId);
        }

        _items.Remove(itemId);
    }

    private List<StudioContentItemReference> FindReferencingItemsLocked(StudioContentItemRecord target)
    {
        var targetId = target.ItemId.ToString("D");
        var references = new Dictionary<Guid, StudioContentItemReference>();
        CollectVersionReferencesLocked(target, targetId, references);
        CollectDraftReferencesLocked(target, targetId, references);
        return references.Values
            .OrderBy(r => r.PackageKey, StringComparer.Ordinal)
            .ThenBy(r => r.ItemId)
            .ToList();
    }

    private void CollectVersionReferencesLocked(
        StudioContentItemRecord target,
        string targetId,
        Dictionary<Guid, StudioContentItemReference> references)
    {
        foreach (var item in _items.Values.Where(candidate => candidate.ItemId != target.ItemId))
        {
            if (!_versionsByItem.TryGetValue(item.ItemId, out var versions))
            {
                continue;
            }

            foreach (var versionId in new[] { item.CurrentVersionId, item.PublishedVersionId }.OfType<Guid>().Distinct())
            {
                var version = versions.FirstOrDefault(v => v.VersionId == versionId);
                if (version is not null && version.Dependencies.Any(dep => MatchesTarget(dep.Ref, targetId, target.PackageKey)))
                {
                    references[item.ItemId] = new StudioContentItemReference(
                        item.Family.ToString().ToLowerInvariant(), item.ItemId, item.PackageKey);
                    break;
                }
            }
        }
    }

    private void CollectDraftReferencesLocked(
        StudioContentItemRecord target,
        string targetId,
        Dictionary<Guid, StudioContentItemReference> references)
    {
        foreach (var draft in _drafts.Values.Where(candidate => candidate.ItemId != target.ItemId))
        {
            if (!references.ContainsKey(draft.ItemId)
                && draft.Envelope.Dependencies.Any(dep => MatchesTarget(dep.Ref, targetId, target.PackageKey)))
            {
                references[draft.ItemId] = new StudioContentItemReference(
                    draft.Family.ToString().ToLowerInvariant(), draft.ItemId, draft.PackageKey);
            }
        }
    }

    private static bool MatchesTarget(string? value, string targetId, string packageKey)
        => !string.IsNullOrWhiteSpace(value)
            && (string.Equals(value, targetId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, packageKey, StringComparison.Ordinal));
}
