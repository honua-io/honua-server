// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

// MapServerEndpoints caches tile generations in a process-wide static dictionary.
// Tests that reset or observe that cache must not run in parallel.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MapServerTileGenerationCacheTestGroup
{
    public const string Name = "MapServer tile generation cache";
}
