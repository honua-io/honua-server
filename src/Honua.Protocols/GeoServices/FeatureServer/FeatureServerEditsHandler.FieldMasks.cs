// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerEditsHandler
{
    private static void RejectConflictingRuleTargets(EditOperationContext context)
    {
        if (context.UpdateFeatures.Count == 0 || context.DeleteIds.Count == 0)
        {
            return;
        }

        var conflicts = context.UpdateFeatures
            .Select(static feature => feature.Id)
            .Intersect(context.DeleteIds)
            .ToHashSet();
        if (conflicts.Count == 0)
        {
            return;
        }

        const string message = "An edit batch cannot update and delete the same feature while attribute rules are enabled.";
        context.HasValidationErrors = true;
        RemoveConflictingUpdates(context, conflicts, message);
        RemoveConflictingDeletes(context, conflicts, message);
    }

    private static void RemoveConflictingUpdates(
        EditOperationContext context, HashSet<long> conflicts, string message)
    {
        for (var i = context.UpdateFeatures.Count - 1; i >= 0; i--)
        {
            var id = context.UpdateFeatures[i].Id;
            if (!conflicts.Contains(id))
            {
                continue;
            }

            context.UpdateResults![context.UpdateIndexes[i]] = CreateFailureResult(
                code: GeoServicesEditErrorCodes.ValidationFailed,
                description: message,
                objectId: context.UpdateObjectIds[i],
                globalId: context.UpdateGlobalIds[i]);
            context.UpdateFeatures.RemoveAt(i);
            context.UpdateWriteFeatures.RemoveAt(i);
            context.UpdateIndexes.RemoveAt(i);
            context.UpdateObjectIds.RemoveAt(i);
            context.UpdateGlobalIds.RemoveAt(i);
            context.UpdateGeometryChanged.RemoveAt(i);
            context.UpdateSnapshotPreconditions.Remove(id);
        }
    }

    private static void RemoveConflictingDeletes(
        EditOperationContext context, HashSet<long> conflicts, string message)
    {
        for (var i = context.DeleteIds.Count - 1; i >= 0; i--)
        {
            var id = context.DeleteIds[i];
            if (!conflicts.Contains(id))
            {
                continue;
            }

            context.DeleteResults![context.DeleteIndexes[i]] = CreateFailureResult(
                code: GeoServicesEditErrorCodes.ValidationFailed,
                description: message,
                objectId: context.DeleteResponseObjectIds[i],
                globalId: context.DeleteResponseGlobalIds[i]);
            context.DeleteIds.RemoveAt(i);
            context.DeleteResponseObjectIds.RemoveAt(i);
            context.DeleteResponseGlobalIds.RemoveAt(i);
            context.DeleteFeatures.RemoveAt(i);
            context.DeleteIndexes.RemoveAt(i);
            context.DeleteRulePreconditions.Remove(id);
        }
    }

    private static ImmutableDictionary<string, object?> CarryMaskedStoredAttributes(
        ImmutableDictionary<string, object?>.Builder visibleAttributes,
        Feature stored)
    {
        if (stored.EditValidationAttributes is not { } full)
        {
            return visibleAttributes.ToImmutable();
        }

        var builder = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in visibleAttributes)
        {
            builder[key] = value;
        }

        foreach (var (key, value) in full)
        {
            if (!stored.Attributes.ContainsKey(key) && !builder.ContainsKey(key))
            {
                builder[key] = value;
            }
        }

        return builder.ToImmutable();
    }

    private static Func<FeatureEditRow, IReadOnlyDictionary<string, object?>> CreateEffectiveAttributesResolver(
        long objectId,
        ImmutableDictionary<string, object?> carriedOver)
    {
        var storedRows = new Dictionary<long, Feature> { [objectId] = Feature.Create(objectId, null, carriedOver) };
        return row => FeatureEditGate.EffectiveAttributes(row, storedRows);
    }
}
