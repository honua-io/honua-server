// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.SharedCaching;

// Advertised tile URLs name the catalog revision and the layer's change generation, so an edit or a catalog
// change gives clients new tile addresses at once and a stored tile never stands for newer data under its own
// address. Only a layer in Honua's managed feature table has a complete change log; a source table can be
// written by other software, so its tiles stay unaddressed and rely on lifetimes and purges.
internal static class TileGeneration
{
    internal const string QueryParameter = "g";

    internal static async Task<string?> ResolveAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        if (snapshot.ResolveResource(publication) is not { } resource
            || snapshot.ResolveStorageBinding(publication) is not { } binding
            || !FeatureStorageMapping.IsServerManagedTable(resource, binding)
            || context.RequestServices.GetService<IChangeTracker>() is not { } changeTracker)
        {
            return null;
        }

        var generation = await changeTracker.GetLayerGenerationAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        return string.Create(CultureInfo.InvariantCulture, $"{snapshot.Revision}-{generation}");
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
    internal static async Task UseLifetimeWhenCurrentAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var requested = context.Request.Query[QueryParameter].ToString();
        if (requested.Length == 0
            || !string.Equals(
                requested,
                await ResolveAsync(context, snapshot, publication, storageLayerId, cancellationToken).ConfigureAwait(false),
                StringComparison.Ordinal))
        {
            return;
        }

        var options = context.RequestServices.GetService<IOptionsMonitor<SharedCacheOptions>>()?.CurrentValue ?? new SharedCacheOptions();
        SharedCacheResponse.UseLifetime(context, options.GenerationTile);
    }
}
