// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.SharedCaching;

internal sealed record TileGenerationTarget(MetadataV2GraphSnapshot Snapshot, MetadataV2Layer Publication, int StorageLayerId);

// Advertised tile URLs name the catalog revision and the layer's change generation, so an edit or a catalog
// change gives clients new tile addresses at once and a stored tile never stands for newer data under its own
// address. Only the server's managed feature table has a complete change log; a source table can be written
// by other software, so its tiles stay unaddressed and rely on lifetimes and purges.
internal static class TileGeneration
{
    internal const string QueryParameter = "g";

    // A document naming the generation is kept out of this task's output cache: another task's edit cannot evict it,
    // and replaying it would advertise a superseded address after the CDN purge.
    internal static async Task<string?> AdvertiseAsync(HttpContext context, TileGenerationTarget? target, CancellationToken cancellationToken)
    {
        var generation = await ResolveAsync(context, target, cancellationToken).ConfigureAwait(false);
        if (generation is not null)
        {
            SharedCacheResponse.MarkGenerationAddressed(context);
        }

        return generation;
    }

    private static async Task<string?> ResolveAsync(HttpContext context, TileGenerationTarget? target, CancellationToken cancellationToken)
    {
        if (target is null
            || !IsManagedFeatureTable(target)
            || context.RequestServices.GetService<IChangeTracker>() is not { } changeTracker
            || await changeTracker.GetLayerGenerationAsync(target.StorageLayerId, cancellationToken).ConfigureAwait(false) is not { } generation)
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{target.Snapshot.Revision}-{generation}");
    }

    internal static string Address(string tileUrl, string? generation)
    {
        if (generation is null)
        {
            return tileUrl;
        }

        var separator = tileUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return string.Create(CultureInfo.InvariantCulture, $"{tileUrl}{separator}{QueryParameter}={Uri.EscapeDataString(generation)}");
    }

    // Only a tile requested at the layer's current generation is kept long. An older generation's address
    // was rendered from newer data than it names, and a future one could be requested before the layer
    // reaches it; both keep the ordinary tile lifetime.
    internal static async Task MarkWhenCurrentAsync(HttpContext context, TileGenerationTarget target, CancellationToken cancellationToken)
    {
        var requested = context.Request.Query[QueryParameter].ToString();
        if (requested.Length > 0
            && string.Equals(requested, await ResolveAsync(context, target, cancellationToken).ConfigureAwait(false), StringComparison.Ordinal))
        {
            SharedCacheResponse.MarkCurrentGeneration(context);
        }
    }

    private static bool IsManagedFeatureTable(TileGenerationTarget target)
        => target.Snapshot.ResolveResource(target.Publication) is { } resource
           && target.Snapshot.ResolveStorageBinding(target.Publication) is { } binding
           && FeatureStorageMapping.IsServerManagedTable(resource, binding)
           && FeatureStorageMapping.FromMetadata(resource, binding).IsManagedFeatureTableInSchema(target.Snapshot.ManagedFeatureSchema);
}
