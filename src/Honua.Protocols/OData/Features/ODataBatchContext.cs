// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.OData;

internal static class ODataBatchContext
{
    private const string SuppressMutationSideEffectsItemKey = "Honua.OData.Batch.SuppressMutationSideEffects";
    private const string MutatedStorageLayerIdItemKey = "Honua.OData.Batch.MutatedStorageLayerId";

    public static void SuppressMutationSideEffects(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[SuppressMutationSideEffectsItemKey] = true;
    }

    public static bool ShouldSuppressMutationSideEffects(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(SuppressMutationSideEffectsItemKey, out var value) &&
               value is true;
    }

    public static void RecordMutatedStorageLayerId(HttpContext context, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[MutatedStorageLayerIdItemKey] = storageLayerId;
    }

    public static int? GetMutatedStorageLayerId(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(MutatedStorageLayerIdItemKey, out var value) &&
               value is int storageLayerId
            ? storageLayerId
            : null;
    }
}
