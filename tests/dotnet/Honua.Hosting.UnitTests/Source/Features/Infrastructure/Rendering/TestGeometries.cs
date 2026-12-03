// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

internal static class TestGeometries
{
    public static byte[] WkbPoint(double x, double y)
        => new WKBWriter(ByteOrder.LittleEndian).Write(new Point(x, y));
}
