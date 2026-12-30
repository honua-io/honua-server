// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public class ImageServerMultidimensionalInfoHandlerTests
{
    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IMultidimensionalCoverageStore _store = Substitute.For<IMultidimensionalCoverageStore>();

    private ImageServerMultidimensionalInfoHandler CreateHandler()
        => new(
            _graphProvider,
            new ImageServerMultidimensionalInfoBuilder(_store),
            NullLogger<ImageServerMultidimensionalInfoHandler>.Instance);

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_LayerNotFound_ReturnsNotFound()
    {
        var handler = CreateHandler();
        var context = CreateImageServerContext();

        var result = await handler.GetMultidimensionalInfoAsync(context, 99);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_NoCoverage_ReturnsEmptyVariables()
    {
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MultidimensionalCoverageRegistration>());

        var handler = CreateHandler();
        var context = CreateImageServerContext();

        var result = await handler.GetMultidimensionalInfoAsync(context, 1);

        var json = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which;
        json.Value!.MultidimensionalInfo.Variables.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_RegistrationWithoutMetadata_ReturnsEmptyVariables()
    {
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([CreateRegistration(metadata: null)]);

        var handler = CreateHandler();
        var context = CreateImageServerContext();

        var result = await handler.GetMultidimensionalInfoAsync(context, 1);

        var json = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which;
        json.Value!.MultidimensionalInfo.Variables.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_MultidimensionalCoverage_ReturnsVariablesWithDimensions()
    {
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([CreateRegistration(metadata: CreateTemperatureMetadata())]);

        var handler = CreateHandler();
        var context = CreateImageServerContext();

        var result = await handler.GetMultidimensionalInfoAsync(context, 1);

        var json = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which;

        var variables = json.Value!.MultidimensionalInfo.Variables;
        variables.Should().ContainSingle();

        var variable = variables[0];
        variable.Name.Should().Be("temperature");
        variable.Unit.Should().Be("K");
        variable.Description.Should().Be("Air Temperature");

        variable.Dimensions.Should().HaveCount(3);

        var timeDimension = variable.Dimensions.Should().ContainSingle(d => d.Name == "StdTime").Subject;
        timeDimension.Unit.Should().Be("ISO8601");
        timeDimension.DimensionSize.Should().Be(2);
        timeDimension.Extent.Should().HaveCount(2);
        // A regular axis whose dimensionSize is known surfaces one coordinate value per
        // slice so the slices operation can enumerate it.
        timeDimension.HasRegularIntervals.Should().BeTrue();
        timeDimension.Values.Should().NotBeNull();
        timeDimension.Values!.Should().HaveCount(2)
            .And.Equal(
                DateTimeOffset.UnixEpoch.ToUnixTimeMilliseconds(),
                DateTimeOffset.UnixEpoch.AddDays(1).ToUnixTimeMilliseconds());

        var verticalDimension = variable.Dimensions.Should().ContainSingle(d => d.Name == "StdZ").Subject;
        verticalDimension.Unit.Should().Be("Pa");
        verticalDimension.Extent.Should().Equal(1000.0, 50000.0);
        verticalDimension.DimensionSize.Should().Be(5);
        verticalDimension.HasRegularIntervals.Should().BeTrue();
        // 5 evenly-spaced levels between 1000 and 50000 inclusive.
        verticalDimension.Values!.Should().Equal(1000.0, 13250.0, 25500.0, 37750.0, 50000.0);

        // An unclassified axis is not guessed from its name. "x" here has no
        // HORIZONTAL_X classification, so it stays a generic dimension.
        variable.Dimensions.Should().ContainSingle(d => d.Name == "x")
            .Which.DimensionSize.Should().Be(360);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_LatLonTime_OmitsHorizontalAxesAndAdvertisesStdTime()
    {
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([CreateRegistration(metadata: CreateSeaSurfaceMetadata())]);

        var handler = CreateHandler();
        var context = CreateImageServerContext();

        var result = await handler.GetMultidimensionalInfoAsync(context, 1);

        var variable = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which
            .Value!.MultidimensionalInfo.Variables.Should().ContainSingle().Subject;
        variable.Name.Should().Be("sea_surface_temperature");
        variable.Dimensions.Select(dimension => dimension.Name).Should().Equal("StdTime");
        variable.Dimensions[0].Values.Should().Equal(1_704_067_200_000d, 1_704_153_600_000d);
        variable.Dimensions[0].DimensionSize.Should().Be(2);
    }

    [Fact]
    [Trait("Tier", "Fast")]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_EvenlySpacedDescendingLevels_AdvertisesRegularStoredValues()
    {
        var dimension = await ReadAdvertisedLevelDimensionAsync("1000,750,500");

        dimension.Values.Should().Equal(1000, 750, 500);
        dimension.HasRegularIntervals.Should().BeTrue();
    }

    [Fact]
    [Trait("Tier", "Fast")]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_UnevenlySpacedDescendingLevels_AdvertisesIrregularStoredValues()
    {
        var dimension = await ReadAdvertisedLevelDimensionAsync("1000,850,500");

        dimension.Values.Should().Equal(1000, 850, 500);
        dimension.HasRegularIntervals.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_IrregularTimeAxis_ReportsExactTimestampsAndNotRegular()
    {
        var gdalInfo = """
            {"metadata":{"":{"NETCDF_DIM_EXTRA":"{time}","time#units":"days since 2000-01-01 00:00:00","NETCDF_DIM_time_VALUES":"{0,7305,7671}"}}}
            """;
        var variable = CreateTemperatureMetadata().Variables[0] with
        {
            Dimensions = [new MultidimensionalCoverageDimension("time", 3) { Axis = MultidimensionalAxisKind.Temporal }],
        };
        var metadata = GdalInfoCoverageEnricher.Enrich(
            CreateTemperatureMetadata() with { Temporal = null, Vertical = null, Variables = [variable] },
            gdalInfo);
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([CreateRegistration(metadata)]);

        var result = await CreateHandler().GetMultidimensionalInfoAsync(CreateImageServerContext(), 1);

        var info = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which.Value!.MultidimensionalInfo;
        var dimension = info.Variables.Should().ContainSingle().Which.Dimensions.Should().ContainSingle().Subject;
        double[] expected =
        [
            new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
        ];
        dimension.Name.Should().Be("StdTime");
        dimension.DimensionSize.Should().Be(3);
        dimension.Extent.Should().Equal(expected[0], expected[2]);
        dimension.Values.Should().Equal(expected);
        dimension.HasRegularIntervals.Should().BeFalse();
        ImageServerSlicesBuilder.Build(info)
            .Select(static slice => slice.MultidimensionalDefinition.Single().Values.Single())
            .Should().Equal(expected);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_UnknownTemporalSpacing_OmitsSynthesizedValuesAndMarksIrregular()
    {
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var variable = CreateTemperatureMetadata().Variables[0] with
        {
            Dimensions = [new MultidimensionalCoverageDimension("time", 3) { Axis = MultidimensionalAxisKind.Temporal }],
        };
        var metadata = CreateTemperatureMetadata() with
        {
            Temporal = new TemporalExtent(start, end, StepCount: 3),
            Vertical = null,
            Variables = [variable],
        };
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([CreateRegistration(metadata)]);

        var result = await CreateHandler().GetMultidimensionalInfoAsync(CreateImageServerContext(), 1);

        var info = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which.Value!.MultidimensionalInfo;
        var dimension = info.Variables.Should().ContainSingle().Which.Dimensions.Should().ContainSingle().Subject;
        dimension.Name.Should().Be("StdTime");
        dimension.DimensionSize.Should().Be(3);
        dimension.Extent.Should().Equal(start.ToUnixTimeMilliseconds(), end.ToUnixTimeMilliseconds());
        dimension.Values.Should().BeNull();
        dimension.HasRegularIntervals.Should().BeFalse();
        ImageServerSlicesBuilder.Build(info).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetMultidimensionalInfoAsync_StoredInstantsShorterThanTimeDimension_OmitsMismatchedValues()
    {
        var variable = CreateTemperatureMetadata().Variables[0] with
        {
            Dimensions = [new MultidimensionalCoverageDimension("time", 3) { Axis = MultidimensionalAxisKind.Temporal }],
        };
        var metadata = CreateTemperatureMetadata() with
        {
            Temporal = TemporalExtent.FromStoredInstants(
            [
                new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ]),
            Vertical = null,
            Variables = [variable],
        };
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([CreateRegistration(metadata)]);

        var result = await CreateHandler().GetMultidimensionalInfoAsync(CreateImageServerContext(), 1);

        var info = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which.Value!.MultidimensionalInfo;
        var dimension = info.Variables.Should().ContainSingle().Which.Dimensions.Should().ContainSingle().Subject;
        dimension.Name.Should().Be("StdTime");
        dimension.DimensionSize.Should().Be(3);
        dimension.Values.Should().BeNull();
        dimension.HasRegularIntervals.Should().BeFalse();
        ImageServerSlicesBuilder.Build(info).Should().BeEmpty();
    }

    private async Task<ImageServerMultidimensionalDimension> ReadAdvertisedLevelDimensionAsync(string levels)
    {
        var gdalInfo = """
            {"metadata":{"":{"NETCDF_DIM_EXTRA":"{level}","level#units":"hPa","NETCDF_DIM_level_VALUES":"{LEVELS}"}}}
            """.Replace("LEVELS", levels, StringComparison.Ordinal);
        var variable = CreateTemperatureMetadata().Variables[0] with
        {
            Dimensions = [new MultidimensionalCoverageDimension("level", 3)],
        };
        var metadata = GdalInfoCoverageEnricher.Enrich(
            CreateTemperatureMetadata() with { Vertical = null, Variables = [variable] }, gdalInfo);
        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([CreateRegistration(metadata)]);

        var result = await CreateHandler().GetMultidimensionalInfoAsync(CreateImageServerContext(), 1);

        var dimension = result.Should().BeOfType<JsonHttpResult<MultidimensionalInfoResponse>>().Which
            .Value!.MultidimensionalInfo.Variables.Should().ContainSingle().Which
            .Dimensions.Should().ContainSingle().Subject;
        dimension.Name.Should().Be("StdZ");
        dimension.Extent.Should().Equal(500, 1000);
        dimension.DimensionSize.Should().Be(3);
        return dimension;
    }

    private static MultidimensionalCoverageMetadata CreateSeaSurfaceMetadata() => new()
    {
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Srid = 4326,
        Extent = new RasterExtent { XMin = -122.525, YMin = 37.675, XMax = -122.325, YMax = 37.875, Srid = 4326 },
        Resolution = (0.05, 0.05),
        Temporal = TemporalExtent.FromStoredInstants(
        [
            new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero),
        ]),
        YAxisAscending = true,
        HasYAxisOrientation = true,
        Statistics = new CoverageSampleStatistics(11, 35, 23, null),
        Variables =
        [
            new MultidimensionalCoverageVariable(
                Name: "sea_surface_temperature",
                DataType: "Float32",
                Dimensions:
                [
                    new MultidimensionalCoverageDimension("time", 2) { Axis = MultidimensionalAxisKind.Temporal },
                    new MultidimensionalCoverageDimension("latitude", 4) { Axis = MultidimensionalAxisKind.HorizontalY },
                    new MultidimensionalCoverageDimension("longitude", 4) { Axis = MultidimensionalAxisKind.HorizontalX },
                ],
                ChunkLayout: null,
                Units: "degC",
                LongName: "Sea Surface Temperature",
                StandardName: "sea_surface_temperature",
                NoData: -9999)
        ]
    };

    private static MultidimensionalCoverageMetadata CreateTemperatureMetadata() => new()
    {
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Srid = 4326,
        Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
        Resolution = (1.0, 1.0),
        Temporal = TemporalExtent.FromStoredInstants(
        [
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddDays(1),
        ]),
        Vertical = VerticalExtent.FromStoredLevels([1000, 13250, 25500, 37750, 50000], "Pa"),
        Variables =
        [
            new MultidimensionalCoverageVariable(
                Name: "temperature",
                DataType: "float32",
                Dimensions:
                [
                    new MultidimensionalCoverageDimension("time", 2),
                    new MultidimensionalCoverageDimension("level", 5),
                    new MultidimensionalCoverageDimension("x", 360)
                ],
                ChunkLayout: null,
                Units: "K",
                LongName: "Air Temperature",
                StandardName: "air_temperature",
                NoData: -9999)
        ]
    };

    private static MultidimensionalCoverageRegistration CreateRegistration(
        MultidimensionalCoverageMetadata? metadata)
    {
        return new MultidimensionalCoverageRegistration
        {
            Id = 7,
            LayerId = 1,
            Name = "cube",
            Format = MultidimensionalCoverageFormat.NetCdf4,
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            ObjectKey = "cube.nc",
            Variables = Array.Empty<string>(),
            Metadata = metadata,
            MetadataScannedAt = metadata is null ? null : DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    private static DefaultHttpContext CreateImageServerContext()
        => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/multidimensionalInfo");

}

[Protocol(TestProtocols.ImageServer)]
public class ImageServerSlicesBuilderTests
{
    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public void Build_NoVariables_ReturnsEmpty()
    {
        var slices = ImageServerSlicesBuilder.Build(new ImageServerMultidimensionalInfo());

        slices.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public void Build_DimensionsWithoutEnumerableValues_ReturnsEmpty()
    {
        // Dimensions known only by extent (no enumerable values) cannot be sliced.
        var info = new ImageServerMultidimensionalInfo
        {
            Variables =
            [
                new ImageServerMultidimensionalVariable
                {
                    Name = "temperature",
                    Dimensions =
                    [
                        new ImageServerMultidimensionalDimension
                        {
                            Name = "StdTime",
                            Extent = [0, 86_400_000],
                            DimensionSize = 2
                        }
                    ]
                }
            ]
        };

        ImageServerSlicesBuilder.Build(info).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public void Build_EnumerableValues_ProducesCartesianProductSlices()
    {
        var info = new ImageServerMultidimensionalInfo
        {
            Variables =
            [
                new ImageServerMultidimensionalVariable
                {
                    Name = "temperature",
                    Dimensions =
                    [
                        new ImageServerMultidimensionalDimension
                        {
                            Name = "StdTime",
                            Values = [0, 86_400_000],
                            DimensionSize = 2
                        },
                        new ImageServerMultidimensionalDimension
                        {
                            Name = "StdZ",
                            Values = [1000],
                            DimensionSize = 1
                        }
                    ]
                }
            ]
        };

        var slices = ImageServerSlicesBuilder.Build(info);

        // 2 time values x 1 depth value = 2 slices, each pinning both dimensions.
        slices.Should().HaveCount(2);
        slices[0].SliceId.Should().Be(0);
        slices[1].SliceId.Should().Be(1);

        slices[0].MultidimensionalDefinition.Should().HaveCount(2);
        slices[0].MultidimensionalDefinition.Should()
            .ContainSingle(d => d.DimensionName == "StdTime" && d.VariableName == "temperature")
            .Which.Values.Should().Equal(0);
        slices[0].MultidimensionalDefinition.Should()
            .ContainSingle(d => d.DimensionName == "StdZ")
            .Which.Values.Should().Equal(1000);

        slices[1].MultidimensionalDefinition.Should()
            .ContainSingle(d => d.DimensionName == "StdTime")
            .Which.Values.Should().Equal(86_400_000);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task BuiltInfo_RegularTimeDimension_EnumeratesOneSlicePerStep()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        store.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([CreateRegistration(metadata: CreateFourStepTemporalMetadata())]);

        var info = await new ImageServerMultidimensionalInfoBuilder(store).BuildAsync(1, CancellationToken.None);
        info.Should().NotBeNull();

        var slices = ImageServerSlicesBuilder.Build(info!);

        // dimensionSize:4 on the single temporal dimension => four slices, each pinning
        // one StdTime coordinate.
        slices.Should().HaveCount(4);
        slices.Select(s => s.SliceId).Should().Equal(0, 1, 2, 3);
        slices.Should().OnlyContain(s =>
            s.MultidimensionalDefinition.Length == 1 &&
            s.MultidimensionalDefinition[0].DimensionName == "StdTime" &&
            s.MultidimensionalDefinition[0].VariableName == "temperature" &&
            s.MultidimensionalDefinition[0].Values.Length == 1);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetSlicesAsync_ExcessiveDimensionProduct_ReturnsBadRequest()
    {
        var infoBuilder = Substitute.For<IImageServerMultidimensionalInfoBuilder>();
        infoBuilder.BuildAsync(1, Arg.Any<CancellationToken>())
            .Returns(new ImageServerMultidimensionalInfo
            {
                Variables =
                [
                    new ImageServerMultidimensionalVariable
                    {
                        Name = "temperature",
                        Dimensions =
                        [
                            new ImageServerMultidimensionalDimension
                            {
                                Name = "StdTime",
                                Values = Enumerable.Range(0, 200).Select(i => (double)i).ToArray(),
                                DimensionSize = 200,
                            },
                            new ImageServerMultidimensionalDimension
                            {
                                Name = "StdZ",
                                Values = Enumerable.Range(0, 200).Select(i => (double)i).ToArray(),
                                DimensionSize = 200,
                            },
                        ],
                    },
                ],
            });

        var handler = new ImageServerSlicesHandler(
            ImageServerTestFixtures.BuildGraphWithLayer(1),
            infoBuilder,
            NullLogger<ImageServerSlicesHandler>.Instance);
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/slices");

        var result = await handler.GetSlicesAsync(context, 1, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    private static MultidimensionalCoverageMetadata CreateFourStepTemporalMetadata() => new()
    {
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Srid = 4326,
        Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
        Resolution = (1.0, 1.0),
        Temporal = TemporalExtent.FromStoredInstants(
        [
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddDays(1),
            DateTimeOffset.UnixEpoch.AddDays(2),
            DateTimeOffset.UnixEpoch.AddDays(3),
        ]),
        Variables =
        [
            new MultidimensionalCoverageVariable(
                Name: "temperature",
                DataType: "float32",
                Dimensions: [new MultidimensionalCoverageDimension("time", 4)],
                ChunkLayout: null,
                Units: "K",
                LongName: "Air Temperature",
                StandardName: "air_temperature",
                NoData: -9999)
        ]
    };

    private static MultidimensionalCoverageRegistration CreateRegistration(
        MultidimensionalCoverageMetadata? metadata)
    {
        return new MultidimensionalCoverageRegistration
        {
            Id = 7,
            LayerId = 1,
            Name = "cube",
            Format = MultidimensionalCoverageFormat.NetCdf4,
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            ObjectKey = "cube.nc",
            Variables = Array.Empty<string>(),
            Metadata = metadata,
            MetadataScannedAt = metadata is null ? null : DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}
