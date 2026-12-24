// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices.NAServer;

// What the barriers of one request have used so far.
internal sealed class BarrierInput
{
    public int Vertices { get; set; }

    public GeometryConversionBudget Conversion { get; } = new(maxCurveVertices: null);
}
