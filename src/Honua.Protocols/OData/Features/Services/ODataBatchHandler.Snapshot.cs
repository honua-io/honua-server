// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private sealed record BatchMutationRead(ODataBatchLayerContext Layer, long ObjectId,
        ODataBatchRequestItem Request, Dictionary<(int LayerId, long ObjectId), Feature?> PreparedFeatures);

    private async Task<(Feature Existing, bool IsFirstMutation, ODataBatchResponseItem? Error)> ReadMutationSnapshotAsync(
        BatchMutationRead read, CancellationToken cancellationToken)
    {
        var isFirst = !read.PreparedFeatures.TryGetValue((read.Layer.StorageLayerId, read.ObjectId), out var existing);
        if (isFirst)
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(read.Layer.Publication);
            existing = await read.Layer.Reader.GetAsync(read.Layer.StorageLayerId, read.ObjectId, cancellationToken);
        }
        if (!existing.HasValue)
        {
            return (default, isFirst, CreateErrorResponse(read.Request.Id, 404, "ResourceNotFound",
                $"Feature {read.ObjectId} not found in layer {read.Layer.PublicLayerId}."));
        }
        return DescribeFailedPrecondition(read.Request, read.Layer, existing.Value) is { } failedCondition
            ? (default, isFirst, CreateErrorResponse(read.Request.Id, 412, "PreconditionFailed", failedCondition))
            : (existing.Value, isFirst, null);
    }

    private static Feature MergePreparedSnapshot(Feature baseline, Feature overlay)
    {
        var attributes = MergeAttributeDictionaries(baseline.Attributes, overlay.Attributes);
        var editValidationAttributes = baseline.EditValidationAttributes is { } priorValidation
            ? MergeAttributeDictionaries(priorValidation, overlay.Attributes)
            : null;
        return Feature.Create(overlay.Id, overlay.Geometry, attributes) with
        {
            EditValidationAttributes = editValidationAttributes,
        };
    }

    private static Feature MergeCumulativeUpdate(Feature priorUpdate, Feature overlay)
    {
        var attributes = MergeAttributeDictionaries(priorUpdate.Attributes, overlay.Attributes);
        var removals = MergeExplicitAttributeRemovals(priorUpdate.ExplicitAttributeRemovals, overlay);
        var preservedNames = MergeStringSets(priorUpdate.PreservedAttributeNames, overlay.PreservedAttributeNames);
        return overlay with
        {
            Attributes = attributes,
            PreserveOmittedMaskedAttributes = priorUpdate.PreserveOmittedMaskedAttributes && overlay.PreserveOmittedMaskedAttributes,
            ExplicitAttributeRemovals = removals,
            PreservedAttributeNames = preservedNames,
        };
    }

    private static ImmutableDictionary<string, object?> MergeAttributeDictionaries(
        IReadOnlyDictionary<string, object?> baseline,
        IReadOnlyDictionary<string, object?> overlay)
    {
        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in baseline)
        {
            merged[kvp.Key] = kvp.Value;
        }

        foreach (var kvp in overlay)
        {
            merged[kvp.Key] = kvp.Value;
        }

        return merged.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static ImmutableArray<string> MergeExplicitAttributeRemovals(
        ImmutableArray<string> priorRemovals,
        Feature overlay)
    {
        var retainedPrior = priorRemovals.IsDefaultOrEmpty
            ? []
            : priorRemovals.Where(name => !overlay.Attributes.ContainsKey(name)).ToImmutableArray();
        return MergeStringSets(retainedPrior, overlay.ExplicitAttributeRemovals);
    }

    private static ImmutableArray<string> MergeStringSets(
        ImmutableArray<string> first,
        ImmutableArray<string> second)
    {
        if (first.IsDefaultOrEmpty)
        {
            return second;
        }

        if (second.IsDefaultOrEmpty)
        {
            return first;
        }

        return first.Concat(second).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
    }
}
