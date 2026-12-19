// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Protocols.GeoServices.Tests.Source.ImageServer;

public sealed class ImageServerWave7FollowupsTests
{
    [UnitTheory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-4, 4)]
    [InlineData(4, -4)]
    public void EncodeJpeg_NonPositiveDimensions_ThrowsArgumentOutOfRangeException(int width, int height)
    {
        var act = () => ImageServerRasterSliceEncoder.EncodeJpeg(new byte[16], width, height, 75);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public void EncodeJpeg_OverflowingDimensions_ThrowsOverflowException()
    {
        var act = () => ImageServerRasterSliceEncoder.EncodeJpeg(new byte[16], 32768, 32768, 75);
        act.Should().Throw<OverflowException>();
    }

    [UnitTheory]
    [InlineData("OBJECTID = 9007199254740993", new long[] { 9007199254740993L })]
    [InlineData("OBJECTID <> 9007199254740993", new long[] { 9007199254740992L })]
    [InlineData("OBJECTID > 9007199254740992", new long[] { 9007199254740993L })]
    [InlineData("OBJECTID < 9007199254740993", new long[] { 9007199254740992L })]
    [InlineData("OBJECTID >= 9007199254740993", new long[] { 9007199254740993L })]
    [InlineData("OBJECTID <= 9007199254740992", new long[] { 9007199254740992L })]
    public void CatalogFilter_LargeAdjacentObjectIds_PreservesExactComparison(string where, long[] expected)
    {
        var items = new[]
        {
            new ImageServerCatalogItem { ObjectId = 9007199254740992L, Name = "a", PixelType = "8BUI" },
            new ImageServerCatalogItem { ObjectId = 9007199254740993L, Name = "b", PixelType = "8BUI" },
        };

        new ImageServerCatalogFilterEvaluator().Apply(items, where)
            .Select(static item => item.ObjectId)
            .Should().Equal(expected);
    }

    [UnitTest]
    public void MapRenderingRule_ColormapWithOverflowingChannel_ClampsTo255InsteadOfWrappingToZero()
    {
        var doc = JsonSerializer.Deserialize(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[0,1e400,-1e400,255]]}}""",
            ImageServerJsonContext.Default.RasterFunctionDocument)!;

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(doc);

        mapping.Supported.Should().BeTrue();
        var entry = mapping.Colormap!.Entries.Should().ContainSingle().Subject;
        entry.Red.Should().Be(255);
        entry.Green.Should().Be(0);
        entry.Blue.Should().Be(255);
    }

    [UnitTest]
    public void MapRenderingRule_ColormapWithNonFiniteStopValue_IsInvalid()
    {
        var doc = JsonSerializer.Deserialize(
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[1e400,255,0,0]]}}""",
            ImageServerJsonContext.Default.RasterFunctionDocument)!;

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(doc);

        mapping.Supported.Should().BeFalse();
        mapping.IsNotImplemented.Should().BeFalse();
    }

    [UnitTest]
    public void MapRenderingRule_ClipEnvelopeWithNonFiniteCoordinate_IsInvalid()
    {
        var doc = JsonSerializer.Deserialize(
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"Extent":{"xmin":0,"ymin":0,"xmax":1e400,"ymax":1}}}""",
            ImageServerJsonContext.Default.RasterFunctionDocument)!;

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(doc);

        mapping.Supported.Should().BeFalse();
    }

    [UnitTest]
    public async Task ProjectHandler_EnvelopeWithNonFiniteCoordinate_ReturnsBadRequest()
    {
        var handler = CreateProjectHandler(Substitute.For<IRasterStore>());
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["inSR"] = "4326",
            ["outSR"] = "4326",
            ["geometries"] = """{"geometryType":"esriGeometryEnvelope","geometries":[{"xmin":0,"ymin":0,"xmax":1e400,"ymax":1}]}""",
        };

        var result = await handler.ProjectAsync(new DefaultHttpContext(), 1, values, CancellationToken.None);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task ProjectHandler_ImageSpacePointWithNonFiniteCoordinate_ReturnsBadRequest()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        var primary = ImageServerTestFixtures.CreateSmallRasterInfo(1) with
        {
            Id = 1,
            Srid = 4326,
            SensorMetadata = BuildMinimalRpcMetadata(),
        };
        rasterStore.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>()).Returns(primary);
        rasterStore.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata> { [1] = primary.SensorMetadata! });

        var handler = CreateProjectHandler(rasterStore);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["transformation"] = "image",
            ["outSR"] = "4326",
            ["geometries"] = """{"geometryType":"esriGeometryPoint","geometries":[{"x":1e400,"y":10}]}""",
        };

        var result = await handler.ProjectAsync(new DefaultHttpContext(), 1, values, CancellationToken.None);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static ImageServerProjectHandler CreateProjectHandler(IRasterStore rasterStore)
    {
        var opService = Substitute.For<IGeometryOperationService>();
        var crsDetection = Substitute.For<ICrsDetectionService>();
        var crsRegistry = Substitute.For<ICrsRegistry>();
        var datumCatalog = Substitute.For<IDatumTransformationCatalog>();
        var projection = new ImageServerCoordinateProjection(
            new SpatialReferenceResolver(crsDetection, crsRegistry),
            datumCatalog);
        return new ImageServerProjectHandler(
            opService,
            projection,
            NullLogger<ImageServerProjectHandler>.Instance,
            rasterStore);
    }

    private static RasterSensorMetadata BuildMinimalRpcMetadata()
    {
        return new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 1000, "lineOffset": 800,
                "longOffset": -120.0, "latOffset": 35.0,
                "sampScale": 1000, "lineScl": 800,
                "longScl": 0.05, "latScl": 0.04
            }
            """,
        };
    }
}
