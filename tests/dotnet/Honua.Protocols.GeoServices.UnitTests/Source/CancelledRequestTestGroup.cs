// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

// CancelledRequest reads the CPU time of the process, so these tests run alone.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CancelledRequestTestGroup
{
    public const string Name = "GeoServices cancelled requests";
}
