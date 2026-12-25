// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Geometries;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

[Collection(CancelledRequestTestGroup.Name)]
[Protocol(TestProtocols.GeometryService)]
public sealed class CancelledGeometryDistanceTests
{
    // The limit of a request ends a distance sooner than a test can cancel it, so this one is wider.
    private const long WideLimit = long.MaxValue / 2;

    private static readonly GeometryFactory _factory = new();

    [UnitTest]
    [Operation(Operations.Distance)]
    public Task CancelledRequest_Distance_StopsWork()
    {
        // Every part of one circle is about as far from every part of the other.
        const int vertices = 40_000;
        var (small, large) = (Circle(vertices, 1e-9), Circle(vertices, 1));
        return CancelledRequest.AssertStopsWorkAsync(cancellationToken =>
        {
            GeometryDistance.Between(small, large, new GeometryWorkBudget(WideLimit, cancellationToken));
            return Task.CompletedTask;
        });
    }

    private static LineString Circle(int vertices, double radius)
        => _factory.CreateLineString([.. Enumerable.Range(0, vertices).Select(i => new Coordinate(
            radius * Math.Cos(2 * Math.PI * i / vertices), radius * Math.Sin(2 * Math.PI * i / vertices)))]);
}
