// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

// Without EffectiveAttributes, each row's own attributes are taken as the full row to validate.
public sealed record FeatureEditCheck(MetadataV2Object Resource, FeatureEditHookScope Scope, FeatureEditBatch Batch)
{
    public Func<FeatureEditRow, IReadOnlyDictionary<string, object?>>? EffectiveAttributes { get; init; }

    public IUnsupportedExpressionSink? UnsupportedExpressions { get; init; }

    // The caller cannot read every field of the rows it updates.
    public bool HidesStoredValues { get; init; }

    public IReadOnlyList<FeatureEditHookRejection> Rejections { get; init; } = [];
}

// The pre-write checks every edit protocol shares: contingent values and subtype domains on the effective row, then the plugin before-hooks.
public static partial class FeatureEditGate
{
    // A client error: the row was refused by a contingent-value rule or a plugin, not by a server fault.
    public const int RejectedErrorCode = 400;

    public static Feature ValidationSnapshot(Feature feature)
        => feature with { Attributes = feature.EditValidationAttributes ?? feature.Attributes };

    // The usual message can name the subtype or a stored value, which a caller who cannot read that field must not learn.
    public const string UnreadableDomainMessage = "A field value is outside the domain that applies to this feature.";

    private static string DomainMessage(FeatureEditCheck check, FeatureEditRow row, string message)
        => check.HidesStoredValues && row.Kind == FeatureEditOperationKind.Update ? UnreadableDomainMessage : message;

    private static IEnumerable<FeatureEditHookRejection> SubtypeDomainRejections(FeatureEditCheck check)
    {
        var rows = FeatureEditRows.Enumerate(check.Batch).ToLookup(static row => (row.Kind, row.Index));
        return ValidateSubtypeDomains(check.Resource, check.Batch, check.EffectiveAttributes)
            .Select(rejection => rejection with
            {
                Message = DomainMessage(check, rows[(rejection.Kind, rejection.Index)].First(), rejection.Message),
            });
    }

    // A partial update is checked as the stored row with the update's values applied.
    public static IReadOnlyDictionary<string, object?> EffectiveAttributes(
        FeatureEditRow row,
        IReadOnlyDictionary<long, Feature> storedRows)
    {
        var attributes = row.Feature?.Attributes ?? ImmutableDictionary<string, object?>.Empty;
        if (row.Kind == FeatureEditOperationKind.Create || !storedRows.TryGetValue(row.ObjectId ?? 0, out var stored))
        {
            return attributes;
        }

        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        // Only an explicit replace (carrying its preserved field names) clears omitted stored attributes.
        var preserveAll = row.Feature is not { PreserveOmittedMaskedAttributes: false, PreservedAttributeNames.IsDefaultOrEmpty: false };
        var preserved = row.Feature is { PreservedAttributeNames.IsDefaultOrEmpty: false } feature
            ? feature.PreservedAttributeNames.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var (name, value) in stored.Attributes)
        {
            if (preserveAll || (preserved is not null && preserved.Contains(name)))
            {
                merged[name] = value;
            }
        }

        foreach (var (name, value) in attributes)
        {
            merged[name] = value;
        }

        if (row.Feature is { ExplicitAttributeRemovals.IsDefaultOrEmpty: false } removed)
        {
            foreach (var name in removed.ExplicitAttributeRemovals)
            {
                merged.Remove(name);
            }
        }

        return merged;
    }

    public static async Task<IReadOnlyList<FeatureEditHookRejection>> CheckAsync(
        IFeatureEditHooks hooks,
        FeatureEditCheck check,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        ArgumentNullException.ThrowIfNull(check);
        var batch = check.Batch;
        IReadOnlyList<FeatureEditHookRejection> rejected =
        [
            .. check.Rejections,
            .. ValidateGeometryDimensions(check.Resource, batch)
                .Concat(ValidateVertexDimensions(batch))
                .Concat(ValidateContingentValues(check.Resource, batch, check.EffectiveAttributes))
                .Concat(SubtypeDomainRejections(check))
                .Where(rejection => !check.Rejections.Any(prior => prior.Kind == rejection.Kind && prior.Index == rejection.Index))
                .DistinctBy(rejection => (rejection.Kind, rejection.Index)),
        ];
        if (!hooks.HasHooks || (rejected.Count > 0 && batch.RollbackOnFailure))
        {
            return rejected;
        }

        var remaining = WithoutRejected(WithEffectiveUpdates(batch, check.EffectiveAttributes), rejected);
        if (remaining.IsEmpty)
        {
            return rejected;
        }

        var hookRejections = await hooks
            .RunBeforeAsync(check.Scope, remaining, cancellationToken)
            .ConfigureAwait(false);
        return [.. rejected, .. ToBatchIndexes(batch, rejected, hookRejections)];
    }

    public static IReadOnlyList<FeatureEditHookRejection> ValidateContingentValues(
        MetadataV2Object resource,
        FeatureEditBatch batch,
        Func<FeatureEditRow, IReadOnlyDictionary<string, object?>>? effectiveAttributes = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.ContingentValueGroups.Count == 0
            ? []
            : ValidateWrittenRows(batch, effectiveAttributes, attributes =>
                ContingentValueValidator.Validate(resource, attributes) is { IsValid: false } result
                    ? result.Violations[0].Message
                    : null);
    }

    public static IReadOnlyList<FeatureEditHookRejection> ValidateSubtypeDomains(
        MetadataV2Object resource,
        FeatureEditBatch batch,
        Func<FeatureEditRow, IReadOnlyDictionary<string, object?>>? effectiveAttributes = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Subtypes is null
            ? []
            : ValidateWrittenRows(batch, effectiveAttributes, attributes => SubtypeDomainValidator.Validate(resource, attributes));
    }

    private static List<FeatureEditHookRejection> ValidateWrittenRows(
        FeatureEditBatch batch,
        Func<FeatureEditRow, IReadOnlyDictionary<string, object?>>? effectiveAttributes,
        Func<IReadOnlyDictionary<string, object?>, string?> findViolation)
    {
        var rejections = new List<FeatureEditHookRejection>();
        foreach (var row in FeatureEditRows.Enumerate(batch))
        {
            if (row.Kind != FeatureEditOperationKind.Delete && row.Feature is { } feature &&
                findViolation(effectiveAttributes?.Invoke(row) ?? feature.Attributes) is { } violation)
            {
                rejections.Add(new FeatureEditHookRejection(row.Kind, row.Index, violation));
            }
        }

        return rejections;
    }

    public static FeatureEditBatch WithoutRejected(FeatureEditBatch batch, IReadOnlyList<FeatureEditHookRejection> rejections)
    {
        ArgumentNullException.ThrowIfNull(rejections);
        if (rejections.Count == 0)
        {
            return batch;
        }

        var rejected = rejections.Select(static rejection => (rejection.Kind, rejection.Index)).ToHashSet();
        var rows = FeatureEditRows.Enumerate(batch);
        return batch with
        {
            Operations = batch.Operations.IsDefaultOrEmpty
                ? batch.Operations
                : [.. batch.Operations.Where((_, position) => !rejected.Contains((rows[position].Kind, rows[position].Index)))],
            Creates = Keep(batch.Creates, FeatureEditOperationKind.Create, rejected),
            Updates = Keep(batch.Updates, FeatureEditOperationKind.Update, rejected),
            Deletes = Keep(batch.Deletes, FeatureEditOperationKind.Delete, rejected),
        };
    }

    // Nothing is written: rejected rows carry their reason and every other row reports the rollback.
    public static FeatureEditResult RejectedResult(FeatureEditBatch batch, IReadOnlyList<FeatureEditHookRejection> rejections)
    {
        var messages = Messages(rejections);
        var results = NewResultBuilders();
        foreach (var row in FeatureEditRows.Enumerate(batch))
        {
            results[(int)row.Kind].Add(messages.TryGetValue((row.Kind, row.Index), out var message)
                ? EditOperationResult.Failure(message, RejectedErrorCode, row.ObjectId)
                : EditOperationResult.Success(row.ObjectId ?? 0));
        }

        return FeatureEditResult.Rollback(results[0].ToImmutable(), results[1].ToImmutable(), results[2].ToImmutable());
    }

    // Places the rejected rows back at their batch positions in the result of writing the remaining rows.
    public static FeatureEditResult WithRejectedRows(
        FeatureEditResult written,
        FeatureEditBatch batch,
        IReadOnlyList<FeatureEditHookRejection> rejections)
    {
        if (rejections.Count == 0)
        {
            return written;
        }

        var messages = Messages(rejections);
        var sources = new[] { written.CreateResults, written.UpdateResults, written.DeleteResults };
        var next = new int[3];
        var results = NewResultBuilders();
        foreach (var row in FeatureEditRows.Enumerate(batch))
        {
            var kind = (int)row.Kind;
            if (messages.TryGetValue((row.Kind, row.Index), out var message))
            {
                results[kind].Add(EditOperationResult.Failure(message, RejectedErrorCode, row.ObjectId));
            }
            else if (!sources[kind].IsDefault && next[kind] < sources[kind].Length)
            {
                results[kind].Add(sources[kind][next[kind]++]);
            }
            else if (!sources[kind].IsDefaultOrEmpty)
            {
                // Keep every later row at its request position when a writer reports fewer rows than it was given.
                results[kind].Add(EditOperationResult.Failure("The edit result for this row is missing.", 500, row.ObjectId));
            }
        }

        return written with
        {
            CreateResults = results[0].ToImmutable(),
            UpdateResults = results[1].ToImmutable(),
            DeleteResults = results[2].ToImmutable(),
        };
    }

    private static IEnumerable<FeatureEditHookRejection> ToBatchIndexes(
        FeatureEditBatch batch,
        IReadOnlyList<FeatureEditHookRejection> dropped,
        IReadOnlyList<FeatureEditHookRejection> found)
    {
        if (dropped.Count == 0)
        {
            return found;
        }

        var droppedKeys = dropped.Select(static rejection => (rejection.Kind, rejection.Index)).ToHashSet();
        var kept = FeatureEditRows.Enumerate(batch)
            .Where(row => !droppedKeys.Contains((row.Kind, row.Index)))
            .GroupBy(static row => row.Kind)
            .ToDictionary(static group => group.Key, static group => group.Select(static row => row.Index).ToArray());
        return found.Select(rejection =>
            kept.TryGetValue(rejection.Kind, out var indexes) && rejection.Index >= 0 && rejection.Index < indexes.Length
                ? rejection with { Index = indexes[rejection.Index] }
                : throw new InvalidOperationException("An edit hook rejected a row that is not in the batch."));
    }

    // Hooks and validators judge an update as the full row it produces, as GeoServices applyEdits gives it to them;
    // the write still sends only what the caller submitted.
    private static FeatureEditBatch WithEffectiveUpdates(
        FeatureEditBatch batch,
        Func<FeatureEditRow, IReadOnlyDictionary<string, object?>>? effectiveAttributes)
    {
        if (effectiveAttributes is null)
        {
            return batch;
        }

        var rows = FeatureEditRows.Enumerate(batch);
        var updates = rows.Where(static row => row.Kind == FeatureEditOperationKind.Update).ToArray();
        return batch with
        {
            Updates = batch.Updates.IsDefaultOrEmpty ? batch.Updates :
                [.. batch.Updates.Select((feature, index) => Effective(feature, effectiveAttributes(updates[index])))],
            Operations = batch.Operations.IsDefaultOrEmpty ? batch.Operations :
            [
                .. batch.Operations.Select((operation, position) =>
                    operation.Kind == FeatureEditOperationKind.Update && operation.Feature is { } feature
                        ? operation with { Feature = Effective(feature, effectiveAttributes(rows[position])) }
                        : operation),
            ],
        };
    }

    private static Feature Effective(Feature feature, IReadOnlyDictionary<string, object?> effective)
    {
        var attributes = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in effective)
        {
            attributes[name] = value;
        }

        return feature with { Attributes = attributes.ToImmutable() };
    }

    private static ImmutableArray<T> Keep<T>(
        ImmutableArray<T> items,
        FeatureEditOperationKind kind,
        HashSet<(FeatureEditOperationKind Kind, int Index)> rejected)
        => items.IsDefaultOrEmpty ? items : [.. items.Where((_, index) => !rejected.Contains((kind, index)))];

    private static Dictionary<(FeatureEditOperationKind Kind, int Index), string> Messages(
        IReadOnlyList<FeatureEditHookRejection> rejections)
    {
        var messages = new Dictionary<(FeatureEditOperationKind Kind, int Index), string>();
        foreach (var rejection in rejections)
        {
            messages.TryAdd((rejection.Kind, rejection.Index), rejection.Message);
        }

        return messages;
    }

    private static ImmutableArray<EditOperationResult>.Builder[] NewResultBuilders()
        =>
        [
            ImmutableArray.CreateBuilder<EditOperationResult>(),
            ImmutableArray.CreateBuilder<EditOperationResult>(),
            ImmutableArray.CreateBuilder<EditOperationResult>(),
        ];
}
