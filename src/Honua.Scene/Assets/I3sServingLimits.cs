// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Scene.Assets;

// What one scene may hold and still be served as I3S. A vertex is counted once for every triangle that uses it.
internal static class I3sServingLimits
{
    public const int MaxMeshVertices = 250_000;

    public const int MaxSceneVertices = 500_000;

    public const long MaxSceneMebibytes = 64;

    public const long MaxSceneBytes = MaxSceneMebibytes * 1024 * 1024;

    public const int MaxSceneNodes = 4096;
}
