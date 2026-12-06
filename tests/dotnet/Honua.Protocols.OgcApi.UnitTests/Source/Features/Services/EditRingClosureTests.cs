// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Geometries;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Features.Services;

[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class EditRingClosureTests
{
    private static readonly double[][] UnclosedSquare = [[0, 0], [10, 0], [10, 10], [0, 10]];

    private static readonly Geometry ClosedSquare = new WKTReader().Read("POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0))");

    [UnitTest]
    public void OgcFeaturesDecoder_UnclosedRing_IsStoredClosed()
    {
        var geometryServices = new OgcFeaturesGeometryServices(
            new GeometryService(Options.Create(new LimitsOptions())),
            Substitute.For<ICoordinateTransformService>(),
            Options.Create(new LimitsOptions()));

        var result = geometryServices.TryCreateWkbFromGeoJson(
            new SimpleGeoJsonGeometry { Type = "Polygon", CoordinatesJson = "[[[0,0],[10,0],[10,10],[0,10]]]" },
            3857);

        result.IsSuccess.Should().BeTrue();
        new WKBReader { IsStrict = true }.Read(result.Wkb!).EqualsExact(ClosedSquare).Should().BeTrue();
    }

    [UnitTest]
    public async Task WkbEditValidator_UnclosedRing_IsStoredClosed()
    {
        var geometryValidator = Substitute.For<IGeometryValidator>();
        geometryValidator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GeometryValidationResult.Success()));

        var result = await new FeatureMutationValidator(geometryValidator).ValidateGeometryAsync(
            UnclosedPolygonWkb(UnclosedSquare), MetadataV2GeometryType.Polygon, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        new WKBReader { IsStrict = true }.Read(result.Geometry!).EqualsExact(ClosedSquare).Should().BeTrue();
    }

    [UnitTest]
    public void GeoServicesRing_Unclosed_IsClosedWithItsFirstPosition()
    {
        RingClosure.Close(UnclosedSquare).Should().HaveCount(5).And.EndWith(UnclosedSquare[0]);
    }

    // NetTopologySuite cannot build an unclosed ring, so the WKB a client sends is written by hand.
    private static byte[] UnclosedPolygonWkb(double[][] ring)
    {
        const int headerBytes = 1 + 4 + 4 + 4;
        var wkb = new byte[headerBytes + ring.Length * 16];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(5), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(9), (uint)ring.Length);
        for (var index = 0; index < ring.Length; index++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(headerBytes + index * 16), ring[index][0]);
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(headerBytes + index * 16 + 8), ring[index][1]);
        }

        return wkb;
    }
}
