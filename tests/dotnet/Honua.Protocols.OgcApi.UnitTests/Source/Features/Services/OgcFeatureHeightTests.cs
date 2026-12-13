// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Features.Services;

// GeoJSON edits on a layer with z: the height a client sends is stored, and only a geometry without it is refused.
[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.ODataV4)]
[Operation(Operations.Create)]
public sealed class OgcFeatureHeightTests
{
    private static readonly CrsDefinition Utm10 = new(
        "http://www.opengis.net/def/crs/EPSG/0/26910",
        26910,
        AxisOrder.EastNorth,
        IsGeographic: false);

    [UnitTest]
    public void ConvertGeoJsonToWkb_PositionWithHeight_KeepsZ()
    {
        var wkb = new GeometryService(Options.Create(new LimitsOptions()))
            .ConvertGeoJsonToWkb("""{"type":"LineString","coordinates":[[550000,4180000,50],[550100,4180100,70.25]]}""", 26910);

        new WKBReader().Read(wkb).Coordinates.Select(static coordinate => coordinate.Z).Should().Equal(50, 70.25);
    }

    [UnitTest]
    public async Task TryBuildFeatureAsync_PointWithHeightOnZLayer_PassesTheZGateAndKeepsZ()
    {
        var result = await BuildAsync("[550000,4180000,50]");

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        new WKBReader().Read(result.Feature!.Value.Geometry).Coordinate.Z.Should().Be(50);
        FeatureEditGate.ValidateGeometryDimensions(ZLayer(), FeatureEditBatch.Create(creates: [result.Feature!.Value]))
            .Should().BeEmpty();
    }

    [UnitTest]
    public async Task TryBuildFeatureAsync_PointWithoutHeightOnZLayer_IsRefusedByTheZGate()
    {
        var result = await BuildAsync("[550000,4180000]");

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        FeatureEditGate.ValidateGeometryDimensions(ZLayer(), FeatureEditBatch.Create(creates: [result.Feature!.Value]))
            .Should().ContainSingle().Which.Message.Should().Contain("must include z");
    }

    private static Task<OgcFeatureMutationHelpers.FeatureBuildResult> BuildAsync(string coordinates)
    {
        var options = Options.Create(new LimitsOptions());
        var geometryServices = new OgcFeaturesGeometryServices(
            new GeometryService(options),
            Substitute.For<ICoordinateTransformService>(),
            options);
        var geometryValidator = Substitute.For<IGeometryValidator>();
        geometryValidator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GeometryValidationResult.Success()));

        return OgcFeatureMutationHelpers.TryBuildFeatureAsync(
            ZLayer(),
            new GeoJsonFeature { Geometry = new SimpleGeoJsonGeometry { Type = "Point", CoordinatesJson = coordinates } },
            Utm10,
            geometryServices,
            new FeatureMutationValidator(geometryValidator),
            objectId: 0,
            isUpdate: false,
            CancellationToken.None);
    }

    private static MetadataV2Object ZLayer() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "26910", Name = "elevated" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Display = new MetadataV2ObjectDisplay { HasZ = true },
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = new MetadataV2SpatialReference { Srid = 26910, Crs = "EPSG:26910" },
            GeometryType = MetadataV2GeometryType.Point
        }
    };
}
