// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Validation;

[Protocol(TestProtocols.FeatureServer)]
[Protocol(TestProtocols.OgcApiFeatures)]
[Protocol(TestProtocols.Wfs20)]
[Operation(Operations.Create)]
public sealed class FeatureMutationGeometryTypeTests
{
    [UnitTest]
    public async Task ValidateGeometryAsync_PointIntoPolygonLayer_IsRejected()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2GeometryType.Polygon), Wkb("POINT (1 2)"), CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be("Geometry type Point does not match the layer geometry type Polygon.");
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_InputGeometryCollectionIntoPolygonLayer_IsRejected()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());

        var result = await validator.ValidateGeometryAsync(
            Resource(MetadataV2GeometryType.Polygon),
            Wkb("GEOMETRYCOLLECTION (POLYGON ((0 0, 1 0, 1 1, 0 1, 0 0)))"),
            CancellationToken.None);

        result.IsValid.Should().BeFalse();
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_MultiFormsOfLayerFamily_AreAccepted()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());

        (await validator.ValidateGeometryAsync(Resource(MetadataV2GeometryType.Polygon),
            Wkb("MULTIPOLYGON (((0 0, 1 0, 1 1, 0 1, 0 0)))"), CancellationToken.None)).IsValid.Should().BeTrue();
        (await validator.ValidateGeometryAsync(Resource(MetadataV2GeometryType.MultiLineString),
            Wkb("LINESTRING (0 0, 1 1)"), CancellationToken.None)).IsValid.Should().BeTrue();
        (await validator.ValidateGeometryAsync(Resource(MetadataV2GeometryType.Point),
            Wkb("MULTIPOINT ((0 0), (1 1))"), CancellationToken.None)).IsValid.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(MetadataV2GeometryType.MultiPoint, "POINT (1 2)", "MultiPoint")]
    [InlineData(MetadataV2GeometryType.MultiLineString, "LINESTRING (0 0, 1 1)", "MultiLineString")]
    [InlineData(MetadataV2GeometryType.MultiPolygon, "POLYGON ((0 0, 1 0, 1 1, 0 0))", "MultiPolygon")]
    public async Task ValidateGeometryAsync_SinglePartOnMultiLayer_PromotesGeometry(
        MetadataV2GeometryType layerType, string wkt, string expectedType)
    {
        var validator = CreateValidator(GeometryValidationResult.Success());
        var result = await validator.ValidateGeometryAsync(Resource(layerType), Wkb(wkt), CancellationToken.None);
        result.IsValid.Should().BeTrue();
        new WKBReader().Read(result.Geometry!).GeometryType.Should().Be(expectedType);
    }

    [UnitTheory]
    [InlineData("POINT Z EMPTY", true, false)]
    [InlineData("POINT M EMPTY", false, true)]
    [InlineData("POINT ZM EMPTY", true, true)]
    [InlineData("POINT ZM (1 2 3 4)", true, true)]
    public void Enforce_PromotesPointWithoutLosingDeclaredDimensions(string wkt, bool z, bool m)
    {
        var geometry = new WKTReader().Read(wkt);
        geometry.SRID = 4326;
        var source = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true, emitZ: z, emitM: m).Write(geometry);
        var result = GeometryTypeEnforcement.Enforce(source, MetadataV2GeometryType.MultiPoint);
        result.IsValid.Should().BeTrue();
        var promoted = new WKBReader().Read(result.Geometry!);
        promoted.Should().BeOfType<MultiPoint>();
        promoted.SRID.Should().Be(4326);
        var type = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(result.Geometry!.AsSpan(1, 4));
        ((type & 0x80000000u) != 0).Should().Be(z);
        ((type & 0x40000000u) != 0).Should().Be(m);
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_UnconstrainedLayers_AcceptAnyGeometryType()
    {
        var validator = CreateValidator(GeometryValidationResult.Success());

        foreach (var layerType in new[]
                 {
                     MetadataV2GeometryType.None,
                     MetadataV2GeometryType.Mixed,
                     MetadataV2GeometryType.GeometryCollection
                 })
        {
            (await validator.ValidateGeometryAsync(Resource(layerType), Wkb("POINT (1 2)"), CancellationToken.None))
                .IsValid.Should().BeTrue(layerType.ToString());
        }

        (await validator.ValidateGeometryAsync(
            new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "no-spatial", Name = "no-spatial" } },
            Wkb("POINT (1 2)"),
            CancellationToken.None)).IsValid.Should().BeTrue();
    }

    private static FeatureMutationValidator CreateValidator(GeometryValidationResult validationResult)
    {
        var geometryValidator = Substitute.For<IGeometryValidator>();
        geometryValidator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(validationResult));
        return new FeatureMutationValidator(geometryValidator);
    }

    private static MetadataV2Object Resource(MetadataV2GeometryType geometryType) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = geometryType
        }
    };

    private static byte[] Wkb(string wkt) => new WKBWriter().Write(new WKTReader().Read(wkt));
}
