// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Features.FileImport;

// Longitude within ±180 and latitude within ±90. NaN ordinates are left to the geometry checks.
internal static class GeographicCoordinateRange
{
    public static bool Contains(Coordinate coordinate)
        => !(Math.Abs(coordinate.X) > 180) && !(Math.Abs(coordinate.Y) > 90);
}
