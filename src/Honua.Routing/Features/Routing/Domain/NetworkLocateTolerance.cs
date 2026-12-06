// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Routing.Features.Routing.Domain;

// A stop, facility or incident farther than this from the network is unlocated, the way Esri network
// analysis treats it; the services advertise the same value as their snap tolerance.
public static class NetworkLocateTolerance
{
    public const int MaximumSnapDistanceMeters = 20_000;
}
