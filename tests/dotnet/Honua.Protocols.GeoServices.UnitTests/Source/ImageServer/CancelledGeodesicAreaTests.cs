// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Collection(CancelledRequestTestGroup.Name)]
[Protocol(TestProtocols.ImageServer)]
public sealed class CancelledGeodesicAreaTests
{
    // The step limit ends an area sooner than a test can cancel it, so this one is wider.
    private const long WideStepLimit = long.MaxValue / 2;

    [UnitTest]
    [Operation(Operations.Query)]
    public Task CancelledRequest_GeodesicArea_StopsWork()
    {
        var ring = Enumerable.Range(0, 40_000).Select(static i => (i % 2 == 0 ? 0d : 179d, 0d)).ToArray();
        return CancelledRequest.AssertStopsWorkAsync(cancellationToken =>
        {
            ImageServerMensurationMath.GeodesicRingAreaSquareMeters(ring, new MensurationBudget(cancellationToken, WideStepLimit));
            return Task.CompletedTask;
        });
    }
}
