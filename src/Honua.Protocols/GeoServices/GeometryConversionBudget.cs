// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices;

// What the geometries of one request may cost to convert. The work of nesting rings is shared by all
// of them, so that many geometries cannot each spend a full allowance.
internal sealed class GeometryConversionBudget(int? maxCurveVertices)
{
    public int? MaxCurveVertices { get; } = maxCurveVertices;

    public RingCoverageTester RingCoverage { get; } = new(RingCoverageTester.DefaultWorkLimit);
}
