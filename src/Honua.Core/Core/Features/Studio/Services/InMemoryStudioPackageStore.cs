// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;

namespace Honua.Core.Features.Studio.Services;

public sealed partial class InMemoryStudioPackageStore : IStudioPackageStore
{
    private const int DefaultListLimit = 25;
    private const int MaxListLimit = 200;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, StudioPackageDraft> _drafts = new();
    private readonly Dictionary<Guid, StudioContentItemRecord> _items = new();
    private readonly Dictionary<Guid, List<StudioContentVersion>> _versionsByItem = new();
    private readonly Dictionary<Guid, (StudioVersionCheckpoint Checkpoint, StudioContentVersion Version)> _checkpointVersions = new();
    private readonly HashSet<Guid> _acknowledgedCheckpointVersions = new();
    private readonly Dictionary<Guid, StudioPublicationRequest> _publicationRequests = new();
    private readonly Dictionary<Guid, StudioRollbackRequest> _rollbackRequests = new();

    public StudioPackagePersistenceMode PersistenceMode => StudioPackagePersistenceMode.InMemory;

    public Task<StudioPackageDraft> CreateDraftAsync(StudioPackageDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            EnsurePackageKeyAvailable(draft);
            if (_items.TryGetValue(draft.ItemId, out var existingItem)
                && !string.Equals(existingItem.OwnerId, draft.OwnerId, StringComparison.Ordinal)
                && (!draft.ExpectedExistingItemPresent
                    || !string.Equals(existingItem.OwnerId, draft.ExpectedExistingItemOwnerId, StringComparison.Ordinal)))
            {
                // Ownership is immutable. Keep this check inside the same lock as
                // the item upsert so a pointer lookup followed by draft creation
                // cannot authorize against a stale, ownerless snapshot.
                throw new StudioCompositionConflictException("Studio content item is owned by another caller.");
            }

            var item = GetOrCreateItem(draft.ItemId, draft.PackageKey, draft.WorkspaceId, draft.Family, draft.OwnerId, draft.TenantId, draft.CreatedBy, draft.CreatedAt);
            _items[draft.ItemId] = existingItem is { } existingOwnerItem
                && !string.Equals(existingOwnerItem.OwnerId, draft.OwnerId, StringComparison.Ordinal)
                ? item
                : item with
                {
                    PackageKey = draft.PackageKey,
                    WorkspaceId = draft.WorkspaceId,
                    Family = draft.Family,
                    UpdatedBy = draft.UpdatedBy,
                    UpdatedAt = draft.UpdatedAt,
                };
            var stored = SnapshotDraft(draft);
            _drafts.Add(draft.DraftId, stored);
            return Task.FromResult(SnapshotDraft(stored));
        }
    }

    public Task<StudioPackageDraft?> GetDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _drafts.TryGetValue(draftId, out var draft);
            return Task.FromResult(draft is null ? null : SnapshotDraft(draft));
        }
    }

    public Task<StudioPackageDraft?> UpdateDraftAsync(StudioPackageDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_drafts.TryGetValue(draft.DraftId, out var existing))
            {
                return Task.FromResult<StudioPackageDraft?>(null);
            }

            if (draft.Generation != existing.Generation)
            {
                throw new InvalidOperationException("Stale draft generation; refresh and retry.");
            }

            EnsurePackageKeyAvailable(draft);
            var updated = SnapshotDraft(draft with { Generation = existing.Generation + 1 });
            ArchiveDraftRevision(existing);
            _drafts[draft.DraftId] = updated;
            _items[draft.ItemId] = GetOrCreateItem(draft.ItemId, draft.PackageKey, draft.WorkspaceId, draft.Family, draft.OwnerId, draft.TenantId, draft.CreatedBy, draft.CreatedAt) with
            {
                PackageKey = draft.PackageKey,
                WorkspaceId = draft.WorkspaceId,
                Family = draft.Family,
                UpdatedBy = draft.UpdatedBy,
                UpdatedAt = draft.UpdatedAt,
            };
            return Task.FromResult<StudioPackageDraft?>(SnapshotDraft(updated));
        }
    }

    public Task<bool> DeleteDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
        => DeleteDraftCoreAsync(draftId, null, cancellationToken);

    public Task<bool> DeleteDraftAsync(Guid draftId, long expectedGeneration, CancellationToken cancellationToken = default)
        => DeleteDraftCoreAsync(draftId, expectedGeneration, cancellationToken);

    private Task<bool> DeleteDraftCoreAsync(Guid draftId, long? expectedGeneration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_drafts.TryGetValue(draftId, out var draft))
            {
                return Task.FromResult(false);
            }

            if (expectedGeneration.HasValue && draft.Generation != expectedGeneration.Value)
            {
                throw new InvalidOperationException("Stale draft generation; refresh and retry.");
            }

            _drafts.Remove(draftId);
            _draftRevisions.Remove(draftId);

            // Cascade-delete an orphan content item: if this was the item's last remaining
            // draft and no version has ever been saved for it, the item has nothing openable
            // (no draft, no version) and must not surface in content-item enumeration.
            if (_items.TryGetValue(draft.ItemId, out var item) &&
                item.CurrentVersionId is null &&
                item.PublishedVersionId is null &&
                !_drafts.Values.Any(d => d.ItemId == draft.ItemId))
            {
                _items.Remove(draft.ItemId);
                _versionsByItem.Remove(draft.ItemId);
            }

            return Task.FromResult(true);
        }
    }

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
            return Task.FromResult(true);
        }
    }

    private List<StudioContentItemReference> FindReferencingItemsLocked(StudioContentItemRecord target)
    {
        var targetId = target.ItemId.ToString("D");
        var references = new Dictionary<Guid, StudioContentItemReference>();
        bool Matches(string? value)
            => !string.IsNullOrWhiteSpace(value)
                && (string.Equals(value, targetId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, target.PackageKey, StringComparison.Ordinal));

        foreach (var item in _items.Values.Where(candidate => candidate.ItemId != target.ItemId))
        {
            if (!_versionsByItem.TryGetValue(item.ItemId, out var versions))
            {
                continue;
            }

            foreach (var versionId in new[] { item.CurrentVersionId, item.PublishedVersionId }.OfType<Guid>().Distinct())
            {
                var version = versions.FirstOrDefault(v => v.VersionId == versionId);
                if (version is not null && version.Dependencies.Any(dep => Matches(dep.Ref)))
                {
                    references[item.ItemId] = new StudioContentItemReference(
                        StudioPackageFamilyParsing.ToWireValue(item.Family), item.ItemId, item.PackageKey);
                    break;
                }
            }
        }

        foreach (var draft in _drafts.Values.Where(candidate => candidate.ItemId != target.ItemId))
        {
            if (!references.ContainsKey(draft.ItemId)
                && draft.Envelope.Dependencies.Any(dep => Matches(dep.Ref)))
            {
                references[draft.ItemId] = new StudioContentItemReference(
                    StudioPackageFamilyParsing.ToWireValue(draft.Family), draft.ItemId, draft.PackageKey);
            }
        }

        return references.Values
            .OrderBy(r => r.PackageKey, StringComparer.Ordinal)
            .ThenBy(r => r.ItemId)
            .ToList();
    }

    public Task<StudioContentVersion> CreateVersionAsync(
        StudioPackageDraft draft,
        string? changeNote,
        string? actorId,
        CancellationToken cancellationToken = default) =>
        CreateVersionCoreAsync(draft, changeNote, actorId, checkpoint: null, cancellationToken);

    public Task AdvanceDraftBaseVersionAsync(Guid draftId, Guid versionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_drafts.TryGetValue(draftId, out var existing))
            {
                _drafts[draftId] = existing with { BaseVersionId = versionId };
            }
        }

        return Task.CompletedTask;
    }

    public Task<StudioContentVersion> CreateCheckpointVersionAsync(
        StudioPackageDraft draft,
        string? changeNote,
        string? actorId,
        StudioVersionCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return CreateVersionCoreAsync(draft, changeNote, actorId, checkpoint, cancellationToken);
    }

    public Task<StudioCheckpointedVersion?> GetLatestCheckpointVersionAsync(
        string mapId,
        long afterCursor,
        long throughCursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mapId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var match = _checkpointVersions
                .Where(pair =>
                    !_acknowledgedCheckpointVersions.Contains(pair.Key) &&
                    string.Equals(pair.Value.Checkpoint.MapId, mapId, StringComparison.Ordinal) &&
                    pair.Value.Checkpoint.OperationCursor >= afterCursor &&
                    pair.Value.Checkpoint.OperationCursor <= throughCursor)
                .OrderByDescending(static pair => pair.Value.Checkpoint.OperationCursor)
                .ThenByDescending(static pair => pair.Value.Version.VersionNumber)
                .FirstOrDefault();
            return Task.FromResult(match.Value.Version is null
                ? null
                : new StudioCheckpointedVersion
                {
                    Version = match.Value.Version,
                    Checkpoint = match.Value.Checkpoint,
                });
        }
    }

    public Task AcknowledgeCheckpointVersionAsync(
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_checkpointVersions.ContainsKey(versionId))
            {
                _acknowledgedCheckpointVersions.Add(versionId);
            }

            return Task.CompletedTask;
        }
    }

    private Task<StudioContentVersion> CreateVersionCoreAsync(
        StudioPackageDraft draft,
        string? changeNote,
        string? actorId,
        StudioVersionCheckpoint? checkpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_drafts.TryGetValue(draft.DraftId, out var storedDraft))
            {
                throw new KeyNotFoundException("Studio package draft was not found.");
            }

            var item = GetOrCreateItem(draft.ItemId, draft.PackageKey, draft.WorkspaceId, draft.Family, draft.OwnerId, draft.TenantId, draft.CreatedBy, draft.CreatedAt);
            var versions = GetVersions(draft.ItemId);
            EnsureDraftIsCurrent(draft, storedDraft);
            if (checkpoint is null)
            {
                EnsureDraftBuildsOnCurrentVersion(storedDraft, item, versions);
            }

            var hashInput = StudioPackageHash.ComputeInput(draft.Envelope);
            var version = new StudioContentVersion
            {
                ItemId = draft.ItemId,
                PackageKey = draft.PackageKey,
                WorkspaceId = draft.WorkspaceId,
                OwnerId = draft.OwnerId,
                TenantId = draft.TenantId,
                VersionId = Guid.NewGuid(),
                VersionNumber = versions.Count == 0 ? 1 : versions[^1].VersionNumber + 1,
                ContentHash = StudioPackageHash.ComputeFromInput(hashInput),
                ContentHashInput = Convert.ToBase64String(hashInput),
                Envelope = draft.Envelope,
                Validation = draft.Validation,
                Dependencies = draft.Envelope.Dependencies,
                Provenance = draft.Envelope.Provenance,
                SourceDraftId = draft.DraftId,
                BaseVersionId = draft.BaseVersionId,
                ChangeNote = changeNote,
                CreatedBy = actorId,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            versions.Add(version);
            if (checkpoint is not null)
            {
                _checkpointVersions.Add(version.VersionId, (checkpoint, version));
            }
            _items[draft.ItemId] = item with
            {
                CurrentVersionId = version.VersionId,
                UpdatedBy = actorId,
                UpdatedAt = version.CreatedAt,
            };
            _drafts[draft.DraftId] = _drafts[draft.DraftId] with { BaseVersionId = version.VersionId };
            return Task.FromResult(version);
        }
    }

    private static void EnsureDraftIsCurrent(StudioPackageDraft draft, StudioPackageDraft storedDraft)
    {
        if (storedDraft.Generation != draft.Generation)
        {
            throw new InvalidOperationException("Stale draft generation; refresh and retry.");
        }
    }

    // The current version must be the one this draft was opened from or one it saved.
    private static void EnsureDraftBuildsOnCurrentVersion(
        StudioPackageDraft storedDraft,
        StudioContentItemRecord item,
        List<StudioContentVersion> versions)
    {
        if (item.CurrentVersionId is { } currentVersionId
            && currentVersionId != storedDraft.BaseVersionId
            && versions.FirstOrDefault(existing => existing.VersionId == currentVersionId)?.SourceDraftId != storedDraft.DraftId)
        {
            throw new StudioVersionBaseConflictException(storedDraft.ItemId, storedDraft.BaseVersionId, currentVersionId);
        }
    }

    public Task<IReadOnlyList<StudioContentVersion>> ListVersionsAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<StudioContentVersion> versions = GetVersions(itemId).OrderBy(static v => v.VersionNumber).ToArray();
            return Task.FromResult(versions);
        }
    }

    public Task<StudioContentVersion?> GetVersionAsync(Guid itemId, Guid versionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var version = GetVersions(itemId).FirstOrDefault(v => v.VersionId == versionId);
            return Task.FromResult(version);
        }
    }

    public Task<StudioContentItemPointers?> GetPointersAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_items.TryGetValue(itemId, out var item)
                ? new StudioContentItemPointers
                {
                    ItemId = item.ItemId,
                    CurrentVersionId = item.CurrentVersionId,
                    PublishedVersionId = item.PublishedVersionId,
                    OwnerId = item.OwnerId,
                    TenantId = item.TenantId,
                }
                : null);
        }
    }

    public Task<StudioContentItemListResult> ListContentItemsAsync(
        StudioContentItemQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        var limit = ClampLimit(query.Limit);

        lock (_gate)
        {
            var matched = _items.Values.Where(item => MatchesItemQuery(item, query)).ToList();
            var total = matched.Count;
            IEnumerable<StudioContentItemRecord> ordered = matched
                .OrderByDescending(static item => item.UpdatedAt)
                .ThenByDescending(static item => item.ItemId);

            if (StudioListCursor.TryDecode(query.Cursor, out var cursorUpdatedAt, out var cursorId))
            {
                ordered = ordered.Where(item =>
                    item.UpdatedAt < cursorUpdatedAt
                    || (item.UpdatedAt == cursorUpdatedAt && item.ItemId.CompareTo(cursorId) < 0));
            }

            var page = ordered.Take(limit + 1).ToList();
            string? nextCursor = null;
            if (page.Count > limit)
            {
                var lastKept = page[limit - 1];
                page.RemoveAt(page.Count - 1);
                nextCursor = StudioListCursor.Encode(lastKept.UpdatedAt, lastKept.ItemId);
            }

            IReadOnlyList<StudioContentItemSummary> items = page.Select(ToSummary).ToArray();
            return Task.FromResult(new StudioContentItemListResult
            {
                Items = items,
                Total = total,
                NextCursor = nextCursor,
            });
        }
    }

    public Task<StudioPackageDraftListResult> ListDraftsAsync(
        StudioPackageDraftQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        var limit = ClampLimit(query.Limit);

        lock (_gate)
        {
            var matched = _drafts.Values.Where(draft => MatchesDraftQuery(draft, query)).ToList();
            var total = matched.Count;
            IEnumerable<StudioPackageDraft> ordered = matched
                .OrderByDescending(static draft => draft.UpdatedAt)
                .ThenByDescending(static draft => draft.DraftId);

            if (StudioListCursor.TryDecode(query.Cursor, out var cursorUpdatedAt, out var cursorId))
            {
                ordered = ordered.Where(draft =>
                    draft.UpdatedAt < cursorUpdatedAt
                    || (draft.UpdatedAt == cursorUpdatedAt && draft.DraftId.CompareTo(cursorId) < 0));
            }

            var page = ordered.Take(limit + 1).ToList();
            string? nextCursor = null;
            if (page.Count > limit)
            {
                var lastKept = page[limit - 1];
                page.RemoveAt(page.Count - 1);
                nextCursor = StudioListCursor.Encode(lastKept.UpdatedAt, lastKept.DraftId);
            }

            IReadOnlyList<StudioPackageDraft> items = page.Select(SnapshotDraft).ToArray();
            return Task.FromResult(new StudioPackageDraftListResult
            {
                Items = items,
                Total = total,
                NextCursor = nextCursor,
            });
        }
    }

    private static int ClampLimit(int requested)
        => requested <= 0 ? DefaultListLimit : Math.Min(requested, MaxListLimit);

    private static bool MatchesItemQuery(StudioContentItemRecord item, StudioContentItemQuery query)
    {
        if (query.Families is { Count: > 0 } families && !families.Contains(item.Family))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.WorkspaceId) &&
            !string.Equals(item.WorkspaceId ?? string.Empty, query.WorkspaceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.OwnerId) &&
            !string.Equals(item.OwnerId ?? string.Empty, query.OwnerId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!MatchesTenant(item.TenantId, query.Tenant))
        {
            return false;
        }

        if (query.States is { Count: > 0 } states && !states.Contains(ResolveState(item.CurrentVersionId, item.PublishedVersionId)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.SearchTerm) &&
            !item.PackageKey.Contains(query.SearchTerm.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesDraftQuery(StudioPackageDraft draft, StudioPackageDraftQuery query)
    {
        if (query.Families is { Count: > 0 } families && !families.Contains(draft.Family))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.WorkspaceId) &&
            !string.Equals(draft.WorkspaceId ?? string.Empty, query.WorkspaceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.OwnerId) &&
            !string.Equals(draft.OwnerId ?? string.Empty, query.OwnerId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!MatchesTenant(draft.TenantId, query.Tenant))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.SearchTerm) &&
            !draft.PackageKey.Contains(query.SearchTerm.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesTenant(string? recordTenantId, TenantScopeFilter? scope)
    {
        if (scope is null)
        {
            return true;
        }

        var recorded = TenantOwnership.Normalize(recordTenantId);
        return recorded is null
            ? scope.IncludeUnassigned
            : string.Equals(recorded, scope.TenantId, StringComparison.Ordinal);
    }

    private static StudioContentItemSummary ToSummary(StudioContentItemRecord item) => new()
    {
        ItemId = item.ItemId,
        PackageKey = item.PackageKey,
        WorkspaceId = item.WorkspaceId,
        Family = item.Family,
        State = ResolveState(item.CurrentVersionId, item.PublishedVersionId),
        CurrentVersionId = item.CurrentVersionId,
        PublishedVersionId = item.PublishedVersionId,
        OwnerId = item.OwnerId,
        CreatedBy = item.CreatedBy,
        UpdatedBy = item.UpdatedBy,
        CreatedAt = item.CreatedAt,
        UpdatedAt = item.UpdatedAt,
    };

    private static StudioContentItemState ResolveState(Guid? currentVersionId, Guid? publishedVersionId)
        => publishedVersionId is not null
            ? StudioContentItemState.Published
            : currentVersionId is not null
                ? StudioContentItemState.Current
                : StudioContentItemState.Draft;

    public Task<StudioPublicationRequest> CreatePublicationRequestAsync(
        StudioPublicationRequest request,
        Guid? expectedCurrentVersionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!StudioPackageEnumHelpers.IsDefined(request.Status))
            {
                throw new ArgumentException("Publication request status is not supported.", nameof(request));
            }

            var version = GetVersions(request.ItemId).FirstOrDefault(v => v.VersionId == request.VersionId);
            if (version is null)
            {
                throw new KeyNotFoundException("Studio content version was not found.");
            }

            // The caller validated the proposal against the item's current
            // pointer outside this lock, so re-compare here -- inside the same lock that performs
            // the published-pointer write -- before anything is persisted. A draft saved in the
            // meantime moves current_version_id and must fail the proposal rather than publish a
            // version the reviewer never approved as current.
            if (expectedCurrentVersionId is { } expectedCurrent &&
                request.Status == StudioPublicationRequestStatus.Accepted)
            {
                var actualCurrent = _items.TryGetValue(request.ItemId, out var pointerItem)
                    ? pointerItem.CurrentVersionId
                    : null;
                if (actualCurrent != expectedCurrent)
                {
                    throw new StudioPublicationPointerConflictException(request.ItemId, expectedCurrent, actualCurrent);
                }
            }

            var route = request.Intent?.Route;
            if (request.Status == StudioPublicationRequestStatus.Accepted &&
                !string.IsNullOrWhiteSpace(route))
            {
                var governing = FindGoverningPublicationRequest(route);
                if (governing is not null && governing.ItemId != request.ItemId)
                {
                    throw new StudioPublicationRouteConflictException(
                        route,
                        request.ItemId,
                        governing.ItemId);
                }
            }

            _publicationRequests.Add(request.RequestId, request);
            if (request.Status != StudioPublicationRequestStatus.Accepted)
            {
                return Task.FromResult(request);
            }

            var item = GetOrCreateItem(
                request.ItemId,
                version.PackageKey,
                version.WorkspaceId,
                version.Envelope.Family,
                version.OwnerId,
                version.TenantId,
                request.RequestedBy,
                request.CreatedAt);
            _items[request.ItemId] = item with
            {
                PublishedVersionId = request.VersionId,
                UpdatedBy = request.RequestedBy,
                UpdatedAt = request.CreatedAt,
            };
            return Task.FromResult(request);
        }
    }

    public Task<StudioPublicationRequest?> GetPublicationRequestAsync(
        Guid itemId,
        Guid versionId,
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(
                _publicationRequests.TryGetValue(requestId, out var request) &&
                request.ItemId == itemId &&
                request.VersionId == versionId
                    ? request
                    : null);
        }
    }

    public Task<StudioPublicationRequest?> GetActivePublicationRequestByRouteAsync(
        string route,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(route);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(FindGoverningPublicationRequest(route));
        }
    }

    private StudioPublicationRequest? FindGoverningPublicationRequest(string route)
    {
        // Each item is governed by its newest accepted request. A route has one governing
        // item; CreatePublicationRequestAsync rejects a different item's claim.
        return _publicationRequests.Values
            .Where(static request => request.Status == StudioPublicationRequestStatus.Accepted)
            .GroupBy(static request => request.ItemId)
            .Select(static requests => requests
                .OrderByDescending(static request => request.CreatedAt)
                .ThenByDescending(static request => request.RequestId)
                .First())
            .Where(request => string.Equals(request.Intent?.Route, route, StringComparison.Ordinal))
            .OrderByDescending(static request => request.CreatedAt)
            .ThenByDescending(static request => request.RequestId)
            .FirstOrDefault();
    }

    public Task<StudioRollbackRequest> RollbackAsync(
        Guid itemId,
        Guid targetVersionId,
        StudioRollbackPointer target,
        string? actorId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!StudioPackageEnumHelpers.IsDefined(target))
            {
                throw new ArgumentException("Rollback pointer is not supported.", nameof(target));
            }

            var version = GetVersions(itemId).FirstOrDefault(v => v.VersionId == targetVersionId);
            if (version is null || !_items.TryGetValue(itemId, out var item))
            {
                throw new KeyNotFoundException("Studio content version was not found.");
            }

            var now = DateTimeOffset.UtcNow;
            var updatedItem = item with
            {
                CurrentVersionId = target is StudioRollbackPointer.Current or StudioRollbackPointer.Both ? targetVersionId : item.CurrentVersionId,
                PublishedVersionId = target is StudioRollbackPointer.Published or StudioRollbackPointer.Both ? targetVersionId : item.PublishedVersionId,
                UpdatedBy = actorId,
                UpdatedAt = now,
            };
            _items[itemId] = updatedItem;
            var request = new StudioRollbackRequest
            {
                RequestId = Guid.NewGuid(),
                ItemId = itemId,
                TargetVersionId = targetVersionId,
                Target = target,
                Pointers = new StudioContentItemPointers
                {
                    ItemId = itemId,
                    CurrentVersionId = updatedItem.CurrentVersionId,
                    PublishedVersionId = updatedItem.PublishedVersionId,
                    OwnerId = updatedItem.OwnerId,
                    TenantId = updatedItem.TenantId,
                },
                RequestedBy = actorId,
                Reason = reason,
                CreatedAt = now,
            };
            _rollbackRequests.Add(request.RequestId, request);
            return Task.FromResult(request);
        }
    }

    private StudioContentItemRecord GetOrCreateItem(
        Guid itemId,
        string packageKey,
        string? workspaceId,
        StudioPackageFamily family,
        string? ownerId,
        string? tenantId,
        string? actorId,
        DateTimeOffset timestamp)
    {
        if (_items.TryGetValue(itemId, out var item))
        {
            // Ownership is set once, at creation, and immutable thereafter:
            // an existing item's owner_id is never overwritten by a later draft/version upsert.
            return item;
        }

        return new StudioContentItemRecord(
            itemId,
            packageKey,
            workspaceId,
            family,
            CurrentVersionId: null,
            PublishedVersionId: null,
            OwnerId: ownerId,
            TenantId: tenantId,
            CreatedBy: actorId,
            UpdatedBy: actorId,
            CreatedAt: timestamp,
            UpdatedAt: timestamp);
    }

    private List<StudioContentVersion> GetVersions(Guid itemId)
    {
        if (!_versionsByItem.TryGetValue(itemId, out var versions))
        {
            versions = [];
            _versionsByItem.Add(itemId, versions);
        }

        return versions;
    }

    private void EnsurePackageKeyAvailable(StudioPackageDraft draft)
    {
        var conflicts = _items.Values.Any(item =>
            item.ItemId != draft.ItemId &&
            item.Family == draft.Family &&
            string.Equals(item.PackageKey, draft.PackageKey, StringComparison.Ordinal) &&
            string.Equals(item.WorkspaceId ?? string.Empty, draft.WorkspaceId ?? string.Empty, StringComparison.Ordinal));

        if (conflicts)
        {
            throw new InvalidOperationException("Studio package key conflicts with an existing content item.");
        }
    }

    private sealed record StudioContentItemRecord(
        Guid ItemId,
        string PackageKey,
        string? WorkspaceId,
        StudioPackageFamily Family,
        Guid? CurrentVersionId,
        Guid? PublishedVersionId,
        string? OwnerId,
        string? TenantId,
        string? CreatedBy,
        string? UpdatedBy,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);
}
