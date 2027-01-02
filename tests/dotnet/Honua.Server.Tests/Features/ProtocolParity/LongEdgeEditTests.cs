// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.ProtocolParity;

[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.FeatureServer, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed class LongEdgeEditTests(ProtocolParityFixture fixture)
{
    private static readonly LinePosition[] _longWayRound = [new(-120, 20), new(120, 25)];

    private static readonly LinePosition[] _withIntermediatePoint = [new(-120, 20), new(0, 22), new(120, 25)];

    private readonly ProbeLayerHarness _harness = new(fixture);

    public static TheoryData<string> Edits => [.. LineEditRequests.All.Keys];

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /odata/$batch")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task Edit_EdgeOverHalfTheWorld_IsRefusedNamingTheEdgeAndStoresNothing(string edit)
    {
        var layer = await _harness.PublishProbeLayerAsync(
            ["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { SeedWkt = "LINESTRING (1 2, 3 4)" });
        var requests = new LineEditRequests(fixture, layer);
        var stored = await _harness.ReadStoredShapesAsync(layer);
        var send = LineEditRequests.All[edit];

        var refusal = await send(requests, new LineEdit(stored.Keys.Single(), _longWayRound));
        var afterRefusal = await _harness.ReadStoredShapesAsync(layer);
        var acceptance = await send(requests, new LineEdit(stored.Keys.Single(), _withIntermediatePoint));
        var afterAcceptance = await _harness.ReadStoredShapesAsync(layer);

        refusal.Should().Contain("Edge (-120, 20) to (120, 25) spans 240 degrees of longitude")
            .And.Contain("Split the shape at the antimeridian or add intermediate points.");
        afterRefusal.Should().Equal(stored);
        afterAcceptance.Values.Should().ContainSingle(shape => shape.Contains("0 22", StringComparison.Ordinal), acceptance);
    }
}
