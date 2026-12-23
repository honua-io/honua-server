// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Abstractions;

// A record with no object-store prefix is served from local disk and is not hydrated.
public interface ISceneAssetHydrator
{
    // For consumers that read the scene's files from its local asset root. Call it only after the caller is authorized:
    // the first call on a replica downloads the whole scene.
    Task EnsureLocalAsync(SceneDataset scene, CancellationToken cancellationToken = default);
}
