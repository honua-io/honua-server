// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerMultidimensionalWideAxisTests
{
    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task BuildAsync_VerticalAxisWiderThanADouble_AdvertisesOnlyFiniteValues()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([Registration(WideVerticalMetadata())]);

        var info = await new ImageServerMultidimensionalInfoBuilder(store).BuildAsync(1, CancellationToken.None);

        var vertical = info!.Variables.Single().Dimensions.Single(dimension => dimension.Name == "StdZ");
        (vertical.Values ?? []).Should().OnlyContain(value => double.IsFinite(value));
    }

    private static MultidimensionalCoverageMetadata WideVerticalMetadata() => new()
    {
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Srid = 4326,
        Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
        Resolution = (1.0, 1.0),
        Vertical = new VerticalExtent(-1e308, 1e308, StepCount: 3, Units: "m"),
        Variables =
        [
            new MultidimensionalCoverageVariable(
                Name: "temperature",
                DataType: "float32",
                Dimensions: [new MultidimensionalCoverageDimension("level", 3)],
                ChunkLayout: null,
                Units: "K",
                LongName: "Air Temperature",
                StandardName: "air_temperature",
                NoData: -9999)
        ]
    };

    private static MultidimensionalCoverageRegistration Registration(MultidimensionalCoverageMetadata metadata) => new()
    {
        Id = 7,
        LayerId = 1,
        Name = "cube",
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "bucket",
        ObjectKey = "cube.nc",
        Variables = [],
        Metadata = metadata,
        MetadataScannedAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow
    };
}
