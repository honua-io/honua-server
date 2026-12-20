// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal static class AdminLayerConfigurationTargets
{
    private const int MetadataMutationMaxAttempts = 5;

    internal static MetadataV2StorageResourceResolution Resolve(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var target = snapshot.ResolveStorageResource(storageLayerId);
        return target.IsAmbiguous || IsLayer(target.Resource) ? target : default;
    }

    // A draft, retired or archived layer is not served, so only its storage binding still names it. Counting every
    // bound layer, served or not, keeps the answer the same after the layer's lifecycle changes.
    internal static MetadataV2StorageResourceResolution ResolveServedOrNot(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        var layers = snapshot.Graph.StorageBindings
            .Where(binding => binding.StorageLayerId == storageLayerId)
            .Select(binding => snapshot.Index.ResourcesById.GetValueOrDefault(binding.ResourceId))
            .OfType<MetadataV2Object>()
            .Where(resource => IsLayer(resource) && snapshot.Index.PublicationsByResource[resource.Metadata.Id].Any())
            .DistinctBy(static resource => resource.Metadata.Id)
            .ToArray();
        if (layers.Length > 1)
        {
            return new(null, $"Storage layer {storageLayerId} belongs to more than one resource. Correct its storage bindings before updating its status.");
        }

        var served = Resolve(snapshot, storageLayerId);
        return served.IsAmbiguous || served.Resource is not null ? served : new(layers.FirstOrDefault(), null);
    }

    private static bool IsLayer(MetadataV2Object? resource)
        => resource?.Type is MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table;

    internal static async Task<MetadataV2StorageResourceResolution> WriteAsync(
        IMetadataV2GraphStore graphStore,
        int storageLayerId,
        Func<MetadataV2Object, MetadataV2Object> mutate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(graphStore);
        ArgumentNullException.ThrowIfNull(mutate);

        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var target = Resolve(snapshot, storageLayerId);
            if (target.IsAmbiguous || target.Resource is null)
            {
                return target;
            }

            var resources = snapshot.Graph.Resources.ToArray();
            var mutated = false;
            for (var i = 0; i < resources.Length; i++)
            {
                if (!string.Equals(resources[i].Metadata.Id, target.Resource.Metadata.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                resources[i] = mutate(resources[i]);
                mutated = true;
            }

            if (!mutated)
            {
                return target;
            }

            var updated = snapshot.Graph with
            {
                Resources = resources,
                Revision = snapshot.Graph.Revision + 1,
            };

            try
            {
                _ = await graphStore.SaveAsync(updated, snapshot.Etag, cancellationToken).ConfigureAwait(false);
                return target;
            }
            catch (Exception ex) when (IsEtagMismatch(ex) && attempt < MetadataMutationMaxAttempts)
            {
                // Concurrent etag bump — re-read and re-apply.
            }
        }
    }

    private static bool IsEtagMismatch(Exception exception) =>
        exception is MetadataV2GraphConcurrencyException
        || (exception is InvalidOperationException
            && exception.Message.Contains("etag mismatch", StringComparison.OrdinalIgnoreCase));
}
