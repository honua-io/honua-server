// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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

        var grouped = CollapseByObjectId(rows);

        var hasMore = grouped.Count > limit;
        var pageGroups = hasMore ? grouped.Take(limit).ToList() : grouped;

        // Added features show their current attributes, read in one batch for the page.
        var addedIds = pageGroups
            .Where(group => group.NetOperation == TemporalChangeKind.Insert)
            .Select(group => group.ObjectId)
            .ToHashSet();
        var page = new DiffPage
        {
            ServiceId = serviceId,
            LayerId = layerId,
            AttributesById = await FetchAttributesByIdAsync(storageLayerId, addedIds, cancellationToken).ConfigureAwait(false),
            UpdateImages = await LoadUpdateImagesAsync(UpdatedIn(storageLayerId, (from.Generation, to.Generation), pageGroups), cancellationToken)
                .ConfigureAwait(false)
        };

        var changes = ImmutableArray.CreateBuilder<TemporalFeatureDiff>(pageGroups.Count);
        foreach (var group in pageGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            changes.Add(BuildFeatureDiff(page, group));
        }

        var summary = Summarize(changes, totalChanged);

        var nextCursor = hasMore && pageGroups.Count > 0
            ? EncodeObjectIdCursor(pageGroups[^1].ObjectId)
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

        var hasMore = rows.Count > limit;
        var pageRows = hasMore ? rows.Take(limit).ToList() : rows.ToList();

        var revisions = ImmutableArray.CreateBuilder<TemporalRevision>(pageRows.Count);
        foreach (var row in pageRows)
        {
            revisions.Add(new TemporalRevision(
                Generation: row.Generation,
                Operation: row.Operation,
                ChangedAtUtc: row.ChangedAtUtc.ToUniversalTime(),
                Attribution: row.Attribution));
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

        var resolved = await ResolveHistoryLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        var storageLayerId = resolved.StorageLayerId!.Value;

        var currentGeneration = await _changeTracker.GetCommittedGenerationAsync(cancellationToken).ConfigureAwait(false);
        var target = await _checkpointResolver
            .ResolveAsync(storageLayerId, request.TargetCheckpoint, currentGeneration, cancellationToken)
            .ConfigureAwait(false);

        return await BuildRollbackPlanAsync(serviceId, layerId, storageLayerId, target, currentGeneration, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<TemporalRollbackJobHandle> ExecuteRollbackAsync(
        string serviceId,
        int layerId,
        TemporalRollbackExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolved = await ResolveHistoryLayerAsync(serviceId, layerId, cancellationToken).ConfigureAwait(false);
        var storageLayerId = resolved.StorageLayerId!.Value;

        var currentGeneration = await _changeTracker.GetCommittedGenerationAsync(cancellationToken).ConfigureAwait(false);
        var target = await _checkpointResolver
            .ResolveAsync(storageLayerId, request.TargetCheckpoint, currentGeneration, cancellationToken)
            .ConfigureAwait(false);

        var plan = await BuildRollbackPlanAsync(serviceId, layerId, storageLayerId, target, currentGeneration, cancellationToken)
            .ConfigureAwait(false);

        if (plan.State != TemporalRollbackState.Supported)
        {
            throw new TemporalRollbackNotPermittedException(
                $"Rollback for layer '{layerId}' is not runnable automatically (state: {plan.State}).");
        }

        if (plan.RequiresApproval && !request.Approved)
        {
            throw new TemporalRollbackNotPermittedException(
                "This rollback requires explicit approval; resubmit with approval granted.");
        }

        return await _rollbackRunner
            .SubmitRollbackAsync(serviceId, layerId, storageLayerId, target, request.Reason, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<TemporalRollbackPlan> BuildRollbackPlanAsync(
        string serviceId,
        int layerId,
        int storageLayerId,
        ResolvedTemporalCheckpoint target,
        long currentGeneration,
        CancellationToken cancellationToken)
    {
        // The corrective operation re-applies the layer's state at the target checkpoint. The number of
        // features changed between the target and the current generation is the count the corrective job
        // must touch to restore that state.
        var affected = await _historyStore
            .CountChangedFeaturesAsync(storageLayerId, target.Generation, currentGeneration, cancellationToken)
            .ConfigureAwait(false);
        await RetainedTemporalHistory.EnsureCoversAsync(_changeTracker, target, cancellationToken).ConfigureAwait(false);

        var validation = ImmutableArray.CreateBuilder<TemporalRollbackFinding>();
        var compatibility = ImmutableArray.CreateBuilder<TemporalRollbackFinding>();

        var state = TemporalRollbackState.Supported;
        var requiresApproval = false;

        if (target.Generation >= currentGeneration)
        {
            // Nothing to roll back: the target is already the current state.
            validation.Add(new TemporalRollbackFinding(
                Code: "no-op",
                Severity: TemporalRollbackFindingSeverity.Info,
                Message: "The target checkpoint is already the current state; the rollback is a no-op."));
        }
        else if (affected == 0)
        {
            validation.Add(new TemporalRollbackFinding(
                Code: "no-op",
                Severity: TemporalRollbackFindingSeverity.Info,
                Message: "No features changed since the target checkpoint; the rollback is a no-op."));
        }

        // The corrective path cannot reconstruct prior attribute/geometry snapshots from the DEFAULT
        // change log alone (it records identity and operation only). Inserts since the target can be
        // deleted and deletes can be re-created by id, but updates require the prior row image. We
        // surface this as a compatibility finding and require operator approval whenever updates are in
        // scope, classifying such rollbacks as Supported-with-approval (the corrective job restores what
        // it can and reports the rest), keeping the path honest about the foundation's limits.
        if (affected > 0 && target.Generation < currentGeneration)
        {
            compatibility.Add(new TemporalRollbackFinding(
                Code: "snapshot-unavailable",
                Severity: TemporalRollbackFindingSeverity.Warning,
                Message: "Prior attribute/geometry snapshots are not retained by the change log; the "
                    + "corrective operation restores feature presence and requires operator approval."));
            requiresApproval = true;
        }

        if (validation.Any(f => f.Severity == TemporalRollbackFindingSeverity.Error)
            || compatibility.Any(f => f.Severity == TemporalRollbackFindingSeverity.Error))
        {
            state = TemporalRollbackState.Blocked;
        }

        return new TemporalRollbackPlan(
            ServiceId: serviceId,
            LayerId: layerId,
            TargetCheckpoint: target,
            CurrentGeneration: currentGeneration,
            State: state,
            AffectedFeatureCount: affected,
            ValidationFindings: validation.ToImmutable(),
            CompatibilityFindings: compatibility.ToImmutable(),
            RequiresApproval: requiresApproval);
    }

    private static TemporalUpdateImageQuery UpdatedIn(
        int storageLayerId, (long From, long To) window, IEnumerable<ObjectChangeGroup> pageGroups)
        => new()
        {
            StorageLayerId = storageLayerId,
            FromGeneration = window.From,
            ToGeneration = window.To,
            ObjectIds = pageGroups
                .Where(group => group.NetOperation == TemporalChangeKind.Update)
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
                page.AttributesById.TryGetValue(group.ObjectId, out var currentAttributes);
                return new TemporalFeatureDiff(
                    ObjectId: group.ObjectId,
                    PrimaryClass: TemporalDiffChangeClass.Added,
                    Classes: [TemporalDiffChangeClass.Added],
                    GeometryChanged: false,
                    FieldChanges: BuildCurrentSnapshotFieldChanges(page, currentAttributes),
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
        var masked = _maskingPolicy.IsFieldMasked(page.ServiceId, page.LayerId, field);
        return new TemporalFieldChange(
            Field: field,
            OldValue: masked ? null : values.Old,
            NewValue: masked ? null : values.New,
            Masked: masked);
    }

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

    // Surfaces an added feature's current attributes as the "new" side of the diff, masked per policy.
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
            var masked = _maskingPolicy.IsFieldMasked(page.ServiceId, page.LayerId, field);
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

        public required IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> AttributesById { get; init; }

        public required IReadOnlyDictionary<long, TemporalUpdateImages> UpdateImages { get; init; }
    }

    private sealed record ObjectChangeGroup(
        long ObjectId,
        TemporalChangeKind NetOperation,
        TemporalAttribution? Attribution);
}
