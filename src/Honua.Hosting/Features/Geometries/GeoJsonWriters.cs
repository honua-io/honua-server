// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.IO;

namespace Honua.Infrastructure.Geometries;

// GeoJSON positions carry an optional third ordinate, the height (RFC 7946 §3.1.1). The library writer
// defaults to two dimensions and drops it; every feature output writes the height a geometry holds.
internal static class GeoJsonWriters
{
    public static GeoJsonWriter Create(RingOrientationOption ringOrientation = RingOrientationOption.EnforceRfc9746)
        => new() { Dimension = 3, RingOrientationOption = ringOrientation };
}
