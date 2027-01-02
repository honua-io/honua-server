// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;

namespace Honua.Core.Features.Temporal.Services;

public sealed partial class TemporalHistoryService
{
    public async Task<TemporalDiffResult> DiffAsync(
        string serviceId,
        int layerId,
        TemporalDiffRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolved = await ResolveHistoryLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        await _securityGuard
            .EnsureReadableAsync(ToSecurityTarget(resolved, serviceId, layerId), cancellationToken)
            .ConfigureAwait(false);
        var maskedFields = await _securityGuard
            .ResolveMaskedFieldsAsync(resolved.Resource, cancellationToken)
            .ConfigureAwait(false);
        var storageLayerId = resolved.StorageLayerId!.Value;

        var currentGeneration = await _changeTracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);

        var from = await _checkpointResolver
            .ResolveAsync(storageLayerId, request.From, currentGeneration, cancellationToken)
            .ConfigureAwait(false);
        var to = await _checkpointResolver
            .ResolveAsync(
                storageLayerId,
                request.To ?? TemporalCheckpoint.ForGeneration(currentGeneration),
                currentGeneration,
                cancellationToken)
            .ConfigureAwait(false);

        if (to.Generation < from.Generation)
        {
            throw new TemporalValidationException(
                "The target checkpoint must be at or after the base checkpoint.");
        }

        var limit = NormalizeLimit(request.Limit);
        var afterObjectId = DecodeObjectIdCursor(request.Cursor);

        // Summary counts cover the full diff window; the page is bounded by limit.
        var totalChanged = await _historyStore
            .CountChangedFeaturesAsync(storageLayerId, from.Generation, to.Generation, cancellationToken)
            .ConfigureAwait(false);

        // Read one extra row group beyond the limit to determine whether another page exists. The store
        // orders by object id then generation, so we collapse per object id into a net operation here.
        var rows = await _historyStore
            .GetChangesInWindowAsync(storageLayerId, from.Generation, to.Generation, afterObjectId, limit + 1, cancellationToken)
            .ConfigureAwait(false);
        await RetainedTemporalHistory.EnsureCoversAsync(_changeTracker, from, cancellationToken).ConfigureAwait(false);

        var rawObjectIds = CollectDistinctObjectIds(rows);
        var hasMore = rawObjectIds.Count > limit;
        var pageObjectIds = hasMore ? rawObjectIds.Take(limit).ToList() : rawObjectIds;
        var pageObjectIdSet = pageObjectIds.ToHashSet();
        var pageGroups = CollapseByObjectId(rows)
            .Where(group => pageObjectIdSet.Contains(group.ObjectId))
            .ToList();

        // Prefer committed window images for both updates and inserts; only fall back to live rows when no image was retained.
        var windowImages = await LoadUpdateImagesAsync(
                WindowImagesIn(storageLayerId, (from.Generation, to.Generation), pageGroups),
                cancellationToken)
            .ConfigureAwait(false);
        var uncapturedAddedIds = pageGroups
            .Where(group => group.NetOperation == TemporalChangeKind.Insert
                && (!windowImages.TryGetValue(group.ObjectId, out var image) || image.AttributesAfter is null))
            .Select(group => group.ObjectId)
            .ToHashSet();
        using var layerScope = LayerDefinitionFilterScope.Push(resolved.Publication);
        var page = new DiffPage
        {
            ServiceId = serviceId,
            LayerId = layerId,
            MaskedFields = maskedFields,
            AttributesById = await FetchAttributesByIdAsync(storageLayerId, uncapturedAddedIds, cancellationToken).ConfigureAwait(false),
            UpdateImages = windowImages
        };

        var changes = ImmutableArray.CreateBuilder<TemporalFeatureDiff>(pageGroups.Count);
        foreach (var group in pageGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            changes.Add(BuildFeatureDiff(page, group));
        }

        var summary = Summarize(changes, totalChanged);

        var nextCursor = hasMore && pageObjectIds.Count > 0
            ? EncodeObjectIdCursor(pageObjectIds[^1])
            : null;

        return new TemporalDiffResult(
            ServiceId: serviceId,
            LayerId: layerId,
            FromCheckpoint: from,
            ToCheckpoint: to,
            Summary: summary,
            Changes: changes.ToImmutable(),
            NextCursor: nextCursor);
    }

    public async Task<TemporalTimeline> GetTimelineAsync(
        string serviceId,
        int layerId,
        TemporalTimelineRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ObjectId < 0)
        {
            throw new TemporalValidationException("Object id must be non-negative.");
        }

        var resolved = await ResolveHistoryLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        await _securityGuard
            .EnsureReadableAsync(ToSecurityTarget(resolved, serviceId, layerId), cancellationToken)
            .ConfigureAwait(false);
        var storageLayerId = resolved.StorageLayerId!.Value;

        var currentGeneration = await _changeTracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        var limit = NormalizeLimit(request.Limit);
        var afterGeneration = DecodeGenerationCursor(request.Cursor);

        var rows = await _historyStore
            .GetFeatureRevisionsAsync(new TemporalFeatureRevisionQuery
            {
                StorageLayerId = storageLayerId,
                ObjectId = request.ObjectId,
                AfterGeneration = afterGeneration,
                ThroughGeneration = currentGeneration,
                Limit = limit + 1
            }, cancellationToken)
            .ConfigureAwait(false);

        var compactedThrough = await _changeTracker.GetCompactedThroughGenerationAsync(cancellationToken).ConfigureAwait(false);
        var hasMore = rows.Count > limit;
        var pageRows = hasMore ? rows.Take(limit).ToList() : rows.ToList();

        var revisions = ImmutableArray.CreateBuilder<TemporalRevision>(pageRows.Count);
        foreach (var row in pageRows)
        {
            revisions.Add(new TemporalRevision(
                Generation: row.Generation,
                Operation: row.Operation,
                ChangedAtUtc: row.ChangedAtUtc.ToUniversalTime(),
                Attribution: row.Attribution)
            {
                IsCompactedBaseline = row.Generation <= compactedThrough
            });
        }

        var nextCursor = hasMore && pageRows.Count > 0
            ? EncodeGenerationCursor(pageRows[^1].Generation)
            : null;

        return new TemporalTimeline(
            ServiceId: serviceId,
            LayerId: layerId,
            ObjectId: request.ObjectId,
            CurrentGeneration: currentGeneration,
            Revisions: revisions.ToImmutable(),
            NextCursor: nextCursor);
    }

    public async Task<TemporalRollbackPlan> PlanRollbackAsync(
        string serviceId,
        int layerId,
        TemporalRollbackPlanRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var submission = await ResolveRollbackAsync(serviceId, layerId, request.TargetCheckpoint, cancellationToken).ConfigureAwait(false);
        return await BuildRollbackPlanAsync(submission, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TemporalRollbackJobHandle> ExecuteRollbackAsync(
        string serviceId,
        int layerId,
        TemporalRollbackExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var submission = await ResolveRollbackAsync(serviceId, layerId, request.TargetCheckpoint, cancellationToken).ConfigureAwait(false);
        var plan = await BuildRollbackPlanAsync(submission, cancellationToken).ConfigureAwait(false);

        if (plan.State != TemporalRollbackState.Supported)
        {
            throw new TemporalRollbackNotPermittedException(
                $"Rollback for layer '{layerId}' is not runnable automatically (state: {plan.State}). "
                + string.Join(" ", plan.CompatibilityFindings
                    .Where(static finding => finding.Severity == TemporalRollbackFindingSeverity.Error)
                    .Select(static finding => finding.Message)));
        }

        if (plan.RequiresApproval && !request.Approved)
        {
            throw new TemporalRollbackNotPermittedException(
                "This rollback requires explicit approval; resubmit with approval granted.");
        }

        return await _rollbackRunner
            .SubmitRollbackAsync(submission with { Reason = request.Reason }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<TemporalRollbackSubmission> ResolveRollbackAsync(
        string serviceId,
        int layerId,
        TemporalCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveHistoryLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        await _securityGuard
            .EnsureRollbackAllowedAsync(ToSecurityTarget(resolved, serviceId, layerId), cancellationToken)
            .ConfigureAwait(false);
        if (resolved.IsSourceBacked)
        {
            throw new TemporalNotSupportedException(
                $"Layer '{layerId}' is published over a source table. The change log does not record that table's changes, "
                + "so the layer cannot be rolled back here.");
        }

        var storageLayerId = resolved.StorageLayerId!.Value;
        var currentGeneration = await _changeTracker.GetCommittedGenerationAsync(cancellationToken).ConfigureAwait(false);
        return new TemporalRollbackSubmission
        {
            ServiceId = serviceId,
            LayerId = layerId,
            StorageLayerId = storageLayerId,
            Publication = resolved.Publication,
            Resource = resolved.Resource,
            Target = await _checkpointResolver
                .ResolveAsync(storageLayerId, checkpoint, currentGeneration, cancellationToken)
                .ConfigureAwait(false)
        };
    }

    private async Task<TemporalRollbackPlan> BuildRollbackPlanAsync(
        TemporalRollbackSubmission submission,
        CancellationToken cancellationToken)
    {
        var currentGeneration = await _changeTracker.GetCommittedGenerationAsync(cancellationToken).ConfigureAwait(false);
        var scope = await _historyStore
            .MeasureRollbackAsync(
                new TemporalGenerationWindow(submission.StorageLayerId, submission.Target.Generation, currentGeneration),
                cancellationToken)
            .ConfigureAwait(false);
        await RetainedTemporalHistory.EnsureCoversAsync(_changeTracker, submission.Target, cancellationToken).ConfigureAwait(false);

        var blockers = TemporalRollbackBlockers.Find(scope, submission.Resource);
        var changesLayer = scope.DifferingFeatures > 0;
        return new TemporalRollbackPlan(
            ServiceId: submission.ServiceId,
            LayerId: submission.LayerId,
            TargetCheckpoint: submission.Target,
            CurrentGeneration: currentGeneration,
            State: blockers.IsEmpty ? TemporalRollbackState.Supported : TemporalRollbackState.Blocked,
            AffectedFeatureCount: scope.DifferingFeatures,
            ValidationFindings: changesLayer ? [] : [_alreadyAtCheckpoint],
            CompatibilityFindings: changesLayer ? [_laterChangesUndone, .. blockers] : [],
            RequiresApproval: changesLayer);
    }

    private static readonly TemporalRollbackFinding _alreadyAtCheckpoint = new(
        Code: "no-op",
        Severity: TemporalRollbackFindingSeverity.Info,
        Message: "The layer already matches the target checkpoint; the rollback is a no-op.");

    private static readonly TemporalRollbackFinding _laterChangesUndone = new(
        Code: "later-changes-undone",
        Severity: TemporalRollbackFindingSeverity.Warning,
        Message: "The rollback deletes features added after the checkpoint, re-creates features deleted after it and "
            + "overwrites later edits, so it requires operator approval. Attachment changes are not rolled back.");

    private static TemporalUpdateImageQuery WindowImagesIn(
        int storageLayerId, (long From, long To) window, IEnumerable<ObjectChangeGroup> pageGroups)
        => new()
        {
            StorageLayerId = storageLayerId,
            FromGeneration = window.From,
            ToGeneration = window.To,
            ObjectIds = pageGroups
                .Where(group => group.NetOperation is TemporalChangeKind.Update or TemporalChangeKind.Insert)
                .Select(group => group.ObjectId)
                .ToArray()
        };

    private async Task<IReadOnlyDictionary<long, TemporalUpdateImages>> LoadUpdateImagesAsync(
        TemporalUpdateImageQuery query, CancellationToken cancellationToken)
    {
        var images = await _historyStore.GetUpdateImagesAsync(query, cancellationToken).ConfigureAwait(false);
        return images.ToDictionary(image => image.ObjectId);
    }

    // The class split covers this page only, without the look-ahead group; Total covers the whole window.
    private static TemporalDiffSummary Summarize(IReadOnlyCollection<TemporalFeatureDiff> changes, int totalChanged)
        => new()
        {
            Added = changes.Count(change => change.PrimaryClass == TemporalDiffChangeClass.Added),
            Removed = changes.Count(change => change.PrimaryClass == TemporalDiffChangeClass.Removed),
            AttributeChanged = changes.Count(change => IsUpdate(change) && change.Classes.Contains(TemporalDiffChangeClass.AttributeChanged)),
            GeometryChanged = changes.Count(change => IsUpdate(change) && change.GeometryChanged == true),
            Updated = changes.Count(change => change.PrimaryClass == TemporalDiffChangeClass.Updated),
            Total = totalChanged
        };

    private static bool IsUpdate(TemporalFeatureDiff change)
        => change.PrimaryClass is TemporalDiffChangeClass.AttributeChanged or TemporalDiffChangeClass.GeometryChanged;

    private TemporalFeatureDiff BuildFeatureDiff(DiffPage page, ObjectChangeGroup group)
    {
        switch (group.NetOperation)
        {
            case TemporalChangeKind.Insert:
                var fieldChanges = page.UpdateImages.TryGetValue(group.ObjectId, out var addedImage)
                    && addedImage.AttributesAfter is { } committedAttributes
                        ? BuildWindowSnapshotFieldChanges(page, committedAttributes)
                        : BuildCurrentSnapshotFieldChanges(
                            page,
                            page.AttributesById.GetValueOrDefault(group.ObjectId));
                return new TemporalFeatureDiff(
                    ObjectId: group.ObjectId,
                    PrimaryClass: TemporalDiffChangeClass.Added,
                    Classes: [TemporalDiffChangeClass.Added],
                    GeometryChanged: false,
                    FieldChanges: fieldChanges,
                    Attribution: group.Attribution);
            case TemporalChangeKind.Delete:
                return new TemporalFeatureDiff(
                    ObjectId: group.ObjectId,
                    PrimaryClass: TemporalDiffChangeClass.Removed,
                    Classes: [TemporalDiffChangeClass.Removed],
                    GeometryChanged: false,
                    FieldChanges: [],
                    Attribution: group.Attribution);
            default:
                return page.UpdateImages.TryGetValue(group.ObjectId, out var images) && images.IsCaptured
                    ? BuildUpdateDiff(page, group, images)
                    : UncapturedUpdateDiff(group);
        }
    }

    // An update whose images the change log did not keep is reported as Updated with an unknown geometry change
    // and no field list, rather than guessing which part changed.
    private static TemporalFeatureDiff UncapturedUpdateDiff(ObjectChangeGroup group)
        => new(
            ObjectId: group.ObjectId,
            PrimaryClass: TemporalDiffChangeClass.Updated,
            Classes: [TemporalDiffChangeClass.Updated],
            GeometryChanged: null,
            FieldChanges: [],
            Attribution: group.Attribution);

    private TemporalFeatureDiff BuildUpdateDiff(DiffPage page, ObjectChangeGroup group, TemporalUpdateImages images)
    {
        var fieldChanges = BuildFieldChanges(page, images.AttributesBefore!.Value, images.AttributesAfter!.Value);
        var geometryChanged = images.GeometryChanged!.Value;
        var classes = ImmutableArray.CreateBuilder<TemporalDiffChangeClass>(2);
        if (!fieldChanges.IsEmpty)
        {
            classes.Add(TemporalDiffChangeClass.AttributeChanged);
        }

        if (geometryChanged)
        {
            classes.Add(TemporalDiffChangeClass.GeometryChanged);
        }

        if (classes.Count == 0)
        {
            classes.Add(TemporalDiffChangeClass.Updated);
        }

        return new TemporalFeatureDiff(
            ObjectId: group.ObjectId,
            PrimaryClass: classes[0],
            Classes: classes.ToImmutable(),
            GeometryChanged: geometryChanged,
            FieldChanges: fieldChanges,
            Attribution: group.Attribution);
    }

    // Fields whose value differs between the before and after images, in the after image's order, then fields the
    // update removed.
    private ImmutableArray<TemporalFieldChange> BuildFieldChanges(DiffPage page, JsonElement before, JsonElement after)
    {
        var beforeFields = ReadFields(before);
        var afterFields = ReadFields(after);
        var builder = ImmutableArray.CreateBuilder<TemporalFieldChange>();
        foreach (var (field, newValue) in afterFields)
        {
            var hadValue = beforeFields.TryGetValue(field, out var oldValue);
            if (!hadValue || !JsonElement.DeepEquals(oldValue, newValue))
            {
                builder.Add(FieldChange(page, field, (hadValue ? oldValue : null, newValue)));
            }
        }

        foreach (var (field, oldValue) in beforeFields)
        {
            if (!afterFields.ContainsKey(field))
            {
                builder.Add(FieldChange(page, field, (oldValue, null)));
            }
        }

        return builder.ToImmutable();
    }

    private TemporalFieldChange FieldChange(DiffPage page, string field, (JsonElement? Old, JsonElement? New) values)
    {
        var masked = IsFieldMasked(page, field);
        return new TemporalFieldChange(
            Field: field,
            OldValue: masked ? null : values.Old,
            NewValue: masked ? null : values.New,
            Masked: masked);
    }

    private bool IsFieldMasked(DiffPage page, string field)
        => page.MaskedFields.Contains(field) || _maskingPolicy.IsFieldMasked(page.ServiceId, page.LayerId, field);

    private static OrderedDictionary<string, JsonElement> ReadFields(JsonElement image)
    {
        var fields = new OrderedDictionary<string, JsonElement>(StringComparer.Ordinal);
        if (image.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in image.EnumerateObject())
            {
                fields[property.Name] = property.Value;
            }
        }

        return fields;
    }

    private ImmutableArray<TemporalFieldChange> BuildWindowSnapshotFieldChanges(
        DiffPage page,
        JsonElement attributes)
    {
        var fields = ReadFields(attributes);
        var builder = ImmutableArray.CreateBuilder<TemporalFieldChange>(fields.Count);
        foreach (var (field, value) in fields)
        {
            builder.Add(FieldChange(page, field, (null, value)));
        }

        return builder.ToImmutable();
    }

    // Surfaces an added feature's current attributes as the "new" side of the diff when no stored window image exists.
    private ImmutableArray<TemporalFieldChange> BuildCurrentSnapshotFieldChanges(
        DiffPage page,
        IReadOnlyDictionary<string, object?>? attributes)
    {
        if (attributes is null)
        {
            return ImmutableArray<TemporalFieldChange>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<TemporalFieldChange>(attributes.Count);
        foreach (var (field, value) in attributes)
        {
            var masked = IsFieldMasked(page, field);
            builder.Add(new TemporalFieldChange(
                Field: field,
                OldValue: null,
                NewValue: masked ? null : value,
                Masked: masked));
        }

        return builder.ToImmutable();
    }

    private async Task<ResolvedLayer> ResolveHistoryLayerAsync(
        string serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);

        var temporalColumn = resolved.StorageMapping?.TemporalColumn;
        if (string.IsNullOrWhiteSpace(temporalColumn)
            || resolved.StorageLayerId is null
            || !IsHistoryTrackingTracker(_changeTracker))
        {
            throw new TemporalNotSupportedException(
                $"Layer '{resolved.Resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' "
                + "does not support temporal history reads.");
        }

        return resolved;
    }

    private static List<long> CollectDistinctObjectIds(IReadOnlyList<TemporalChangeRecord> rows)
    {
        var ids = new List<long>();
        long? previous = null;
        foreach (var row in rows)
        {
            if (previous != row.ObjectId)
            {
                ids.Add(row.ObjectId);
                previous = row.ObjectId;
            }
        }

        return ids;
    }

    private static List<ObjectChangeGroup> CollapseByObjectId(IReadOnlyList<TemporalChangeRecord> rows)
    {
        var groups = new List<ObjectChangeGroup>();
        long? currentId = null;
        TemporalChangeKind firstOp = default;
        TemporalChangeKind lastOp = default;
        TemporalAttribution? lastAttribution = null;

        void Flush()
        {
            if (currentId is null)
            {
                return;
            }

            var net = ResolveNetOperation(firstOp, lastOp);
            if (net is { } resolvedNet)
            {
                groups.Add(new ObjectChangeGroup(
                    ObjectId: currentId.Value,
                    NetOperation: resolvedNet,
                    Attribution: lastAttribution));
            }
        }

        foreach (var row in rows)
        {
            if (currentId != row.ObjectId)
            {
                Flush();
                currentId = row.ObjectId;
                firstOp = row.Operation;
            }

            lastOp = row.Operation;
            lastAttribution = row.Attribution;
        }

        Flush();
        return groups;
    }

    // Collapses a feature's first/last operations into a single net change, mirroring the replication
    // collapse: insert+...+delete = omitted; insert+... = insert; ...+delete = delete; else update.
    private static TemporalChangeKind? ResolveNetOperation(TemporalChangeKind first, TemporalChangeKind last)
    {
        if (first == TemporalChangeKind.Insert && last == TemporalChangeKind.Delete)
        {
            return null;
        }

        if (first == TemporalChangeKind.Insert)
        {
            return TemporalChangeKind.Insert;
        }

        if (last == TemporalChangeKind.Delete)
        {
            return TemporalChangeKind.Delete;
        }

        return TemporalChangeKind.Update;
    }

    private static int NormalizeLimit(int? requested)
    {
        if (requested is { } value)
        {
            if (value <= 0)
            {
                throw new TemporalValidationException("Limit must be greater than zero when provided.");
            }

            return Math.Min(value, MaxLimit);
        }

        return DefaultLimit;
    }

    private static long DecodeObjectIdCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0L;
        }

        if (!long.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
        {
            throw new TemporalValidationException("Invalid page cursor.");
        }

        return value;
    }

    private static string EncodeObjectIdCursor(long objectId)
        => objectId.ToString(CultureInfo.InvariantCulture);

    private static long DecodeGenerationCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0L;
        }

        if (!long.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
        {
            throw new TemporalValidationException("Invalid page cursor.");
        }

        return value;
    }

    private static string EncodeGenerationCursor(long generation)
        => generation.ToString(CultureInfo.InvariantCulture);

    private sealed record DiffPage
    {
        public required string ServiceId { get; init; }

        public required int LayerId { get; init; }

        public required ImmutableHashSet<string> MaskedFields { get; init; }

        public required IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> AttributesById { get; init; }

        public required IReadOnlyDictionary<long, TemporalUpdateImages> UpdateImages { get; init; }
    }

    private sealed record ObjectChangeGroup(
        long ObjectId,
        TemporalChangeKind NetOperation,
        TemporalAttribution? Attribution);
}
