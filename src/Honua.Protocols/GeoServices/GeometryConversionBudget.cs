// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Geometries;

namespace Honua.Protocols.GeoServices;

// What a set of geometries may cost to convert. They share the work of nesting rings, so that many
// geometries cannot each spend a full allowance.
internal sealed class GeometryConversionBudget(int? maxCurveVertices)
{
    public int? MaxCurveVertices { get; } = maxCurveVertices;

    public RingCoverageTester RingCoverage { get; } = new(RingCoverageTester.DefaultWorkLimit);
}
