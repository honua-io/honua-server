// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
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
}
