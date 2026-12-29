// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Authentication;

namespace Honua.Infrastructure.Scene;

internal sealed partial class SceneTilesPublishExecutor
{
    // Every reader of a scene downloads the same tiles, so a policy that shows readers different rows
    // or fields cannot be applied to them.
    private async Task RefuseReaderSpecificPoliciesAsync(MetadataV2Object resource, CancellationToken cancellationToken)
    {
        if (await ImmutableArchiveReadPolicy
            .AnyPolicyTargetsLayerAsync(_services, resource.Metadata.Name, cancellationToken)
            .ConfigureAwait(false))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.SourceLayerRestricted}: The layer has a row filter or field mask policy, " +
                "and a scene holds the same rows and fields for every reader. Generate the scene from a layer that no such policy names.");
        }
    }

    // SceneDatasetRecord and scene serving guards do not yet persist or enforce tenant scope
    // or v2 read policies, so refuse publishing layers that declare them.
    private static void RefuseUnenforcedScope(SceneSourceLayer source)
    {
        var resource = source.Resource;
        if (!string.IsNullOrWhiteSpace(resource.Metadata.Tenant))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.SourceLayerRestricted}: The layer is scoped to a tenant, " +
                "and hosted scenes do not yet enforce tenant isolation.");
        }

        if (resource.PolicyIds is { Count: > 0 })
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.SourceLayerRestricted}: The layer references metadata read policies, " +
                "and hosted scenes do not yet enforce them.");
        }

        if (source.Snapshot is null)
        {
            return;
        }

        foreach (var publication in source.Snapshot.Index.PublicationsByResource[resource.Metadata.Id])
        {
            if (!string.IsNullOrWhiteSpace(publication.Metadata.Tenant))
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.SourceLayerRestricted}: A publication for this layer is scoped to a tenant, " +
                    "and hosted scenes do not yet enforce tenant isolation.");
            }

            if (source.Snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
                && !string.IsNullOrWhiteSpace(service.Metadata.Tenant))
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.SourceLayerRestricted}: A service publishing this layer is scoped to a tenant, " +
                    "and hosted scenes do not yet enforce tenant isolation.");
            }
        }
    }

    // The request names the dataset, so once its layers show different rows it does not say which rows the scene is for.
    private static MetadataV2Layer? RequireOnePublishedView(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
    {
        try
        {
            return LayerReadSecurityTarget.ForOnlyLayerOf(snapshot, resource).Layer;
        }
        catch (PublishedLayerNotNamedException ambiguous)
        {
            throw new ValidationException($"{SceneGenerationErrorCodes.SourceLayerRestricted}: {ambiguous.Message}", ambiguous);
        }
    }
}
