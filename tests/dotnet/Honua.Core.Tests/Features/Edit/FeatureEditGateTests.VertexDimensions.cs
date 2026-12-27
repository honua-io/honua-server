// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Geometries;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Features.Edit;

public sealed partial class FeatureEditGateTests
{
    [UnitTest]
    public async Task CheckAsync_RingMixingVerticesWithAndWithoutZ_RefusesThatRowOnly()
    {
        var mixed = Ring(new Coordinate(0, 0), new CoordinateZ(0, 1, 5), new Coordinate(1, 1), new CoordinateZ(1, 0, 7));
        var uniform = Ring(new CoordinateZ(0, 0, 1), new CoordinateZ(0, 1, 5), new CoordinateZ(1, 1, 2), new CoordinateZ(1, 0, 7));
        var batch = FeatureEditBatch.Create(creates: [WithGeometry(uniform), WithGeometry(mixed)]);

        var rejections = await FeatureEditGate.CheckAsync(
            new RejectingHooks("none"), new FeatureEditCheck(Resource(), Scope, batch), CancellationToken.None);

        rejections.Select(static rejection => (rejection.Index, rejection.Message))
            .Should().Equal((1, VertexDimensions.MixedZMessage));
    }

    [UnitTest]
    public async Task CheckAsync_EwkbWithSridMultiPolygonMixingVerticesWithAndWithoutZ_RefusesThatRowOnly()
    {
        var mixed = EwkbMultiPolygonRing(new Coordinate(0, 0), new CoordinateZ(0, 1, 5), new Coordinate(1, 1), new CoordinateZ(1, 0, 7));
        var uniform = EwkbMultiPolygonRing(new CoordinateZ(0, 0, 1), new CoordinateZ(0, 1, 5), new CoordinateZ(1, 1, 2), new CoordinateZ(1, 0, 7));
        var batch = FeatureEditBatch.Create(creates: [WithGeometry(uniform), WithGeometry(mixed)]);

        var rejections = await FeatureEditGate.CheckAsync(
            new RejectingHooks("none"), new FeatureEditCheck(Resource(), Scope, batch), CancellationToken.None);

        rejections.Select(static rejection => (rejection.Index, rejection.Message))
            .Should().Equal((1, VertexDimensions.MixedZMessage));
    }

    private static byte[] Ring(params Coordinate[] corners)
    {
        var factory = new GeometryFactory();
        var polygon = factory.CreatePolygon([.. corners, corners[0]]);
        return new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true).Write(polygon);
    }

    private static byte[] EwkbMultiPolygonRing(params Coordinate[] corners)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var polygon = factory.CreatePolygon([.. corners, corners[0]]);
        var multiPolygon = factory.CreateMultiPolygon([polygon]);
        return new GeometryWkbWriter { EmbedsSrid = true, WritesZ = true }.Write(multiPolygon);
    }

    private static Feature WithGeometry(byte[] wkb)
        => Feature.Create(0, wkb, ImmutableDictionary<string, object?>.Empty.Add("name", "shape").Add("color", "red").Add("size", "S"));
}
