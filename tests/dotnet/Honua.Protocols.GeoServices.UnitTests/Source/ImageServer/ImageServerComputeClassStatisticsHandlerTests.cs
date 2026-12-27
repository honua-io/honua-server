// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Services;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerComputeClassStatisticsHandlerTests
{
    private const string TwoClassDescriptions =
        """{"classes":[{"id":1,"name":"veg","geometry":{"rings":[[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}},{"id":2,"name":"water","geometry":{"rings":[[[2,2],[2,3],[3,3],[3,2],[2,2]]]}}]}""";

    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ImageServerComputeClassStatisticsHandler _handler;

    public ImageServerComputeClassStatisticsHandlerTests()
    {
        _handler = new ImageServerComputeClassStatisticsHandler(
            _graphProvider,
            _rasterStore,
            new RasterClassStatisticsAnalyzer(_rasterStore),
            Options.Create(new ImageServerClassStatisticsOptions()),
            NullLogger<ImageServerComputeClassStatisticsHandler>.Instance);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_InvalidMosaicRule_ReturnsBadRequest()
    {
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["classDescriptions"] = TwoClassDescriptions,
            ["mosaicRule"] = """{"mosaicMethod":"esriMosaicLockRaster"}""",
        };

        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement("raster.temporal-mosaic").Returns(new LicenseEntitlementDecision(
            "raster.temporal-mosaic", true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/computeClassStatistics",
            services => services.AddSingleton(licensing));
        var result = await _handler.ComputeAsync(context, 1, values, CancellationToken.None);
        var errorContext = CreateImageServerContext();
        await result.ExecuteAsync(errorContext);
        errorContext.Response.Body.Position = 0;
        using var json = await System.Text.Json.JsonDocument.ParseAsync(errorContext.Response.Body);
        json.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_LockRasterMosaicRule_RestrictsRastersAndDropsTimeFilter()
    {
        var first = CreateTestRasterInfo() with { Id = 10 };
        var second = CreateTestRasterInfo() with { Id = 20 };
        RasterSelectionQuery capturedQuery = default;
        long[]? capturedIds = null;
        _rasterStore.QueryRastersAsync(
                1,
                Arg.Do<RasterSelectionQuery>(q => capturedQuery = q),
                Arg.Any<CancellationToken>())
            .Returns([first, second]);
        _rasterStore.ReadClippedBandVectorsAsync(
                1,
                Arg.Do<long[]>(ids => capturedIds = ids),
                Arg.Any<RasterMergeStrategy>(),
                Arg.Any<byte[]>(), Arg.Any<int?>(), Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new RasterBandVectorSet { Bands = [1], Pixels = [[1.0], [3.0]] });

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["classDescriptions"] = TwoClassDescriptions,
            ["time"] = "1700000000000",
            ["mosaicRule"] = """{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[20]}""",
        };

        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement("raster.temporal-mosaic").Returns(new LicenseEntitlementDecision(
            "raster.temporal-mosaic", true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/computeClassStatistics",
            services => services.AddSingleton(licensing));
        var result = await _handler.ComputeAsync(context, 1, values, CancellationToken.None);

        result.Should().BeOfType<JsonHttpResult<ComputeClassStatisticsResponse>>();
        capturedQuery.Timestamp.Should().BeNull();
        capturedQuery.TimeStart.Should().BeNull();
        capturedIds.Should().Equal(20);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_TwoClasses_ReturnsHandComputedSignatures()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);

        // Class 1: band1=[1,2,3,4], band2=[2,4,6,8]. Class 2: band1=[5,7], band2=[5,7].
        var callCount = 0;
        _rasterStore.ReadClippedBandVectorsAsync(
                Arg.Any<int>(), Arg.Any<long[]>(), Arg.Any<RasterMergeStrategy>(),
                Arg.Any<byte[]>(), Arg.Any<int?>(), Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return callCount == 1
                    ? new RasterBandVectorSet
                    {
                        Bands = [1, 2],
                        Pixels = [[1.0, 2.0], [2.0, 4.0], [3.0, 6.0], [4.0, 8.0]],
                    }
                    : new RasterBandVectorSet
                    {
                        Bands = [1, 2],
                        Pixels = [[5.0, 5.0], [7.0, 7.0]],
                    };
            });

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["classDescriptions"] = TwoClassDescriptions,
            ["bandIds"] = "0,1",
        };

        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement("raster.temporal-mosaic").Returns(new LicenseEntitlementDecision(
            "raster.temporal-mosaic", true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/computeClassStatistics",
            services => services.AddSingleton(licensing));
        var result = await _handler.ComputeAsync(context, 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ComputeClassStatisticsResponse>>().Which;
        var classes = json.Value!.ClassStatistics;
        classes.Should().HaveCount(2);

        // Class 1 — mean (2.5, 5), sample covariance [[5/3, 10/3],[10/3, 20/3]].
        var c1 = classes[0];
        c1.ClassId.Should().Be(1);
        c1.Name.Should().Be("veg");
        c1.Count.Should().Be(4);
        c1.Bands.Should().Equal(1, 2);
        c1.Mean[0].Should().BeApproximately(2.5, 1e-9);
        c1.Mean[1].Should().BeApproximately(5.0, 1e-9);
        c1.CovarianceMatrix[0][0].Should().BeApproximately(5.0 / 3.0, 1e-9);
        c1.CovarianceMatrix[0][1].Should().BeApproximately(10.0 / 3.0, 1e-9);
        c1.CovarianceMatrix[1][0].Should().BeApproximately(10.0 / 3.0, 1e-9);
        c1.CovarianceMatrix[1][1].Should().BeApproximately(20.0 / 3.0, 1e-9);
        c1.Min.Should().Equal(1.0, 2.0);
        c1.Max.Should().Equal(4.0, 8.0);

        // Class 2 — mean (6, 6), sample covariance (n-1=1) [[2,2],[2,2]].
        var c2 = classes[1];
        c2.ClassId.Should().Be(2);
        c2.Count.Should().Be(2);
        c2.Mean[0].Should().BeApproximately(6.0, 1e-9);
        c2.Mean[1].Should().BeApproximately(6.0, 1e-9);
        c2.CovarianceMatrix[0][0].Should().BeApproximately(2.0, 1e-9);
        c2.CovarianceMatrix[0][1].Should().BeApproximately(2.0, 1e-9);
        c2.CovarianceMatrix[1][1].Should().BeApproximately(2.0, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_LayerNotFound_ReturnsNotFound()
    {
        var context = CreateImageServerContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["classDescriptions"] = TwoClassDescriptions,
        };

        var result = await _handler.ComputeAsync(context, 99, values, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, 404);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_AoiExceedsPixelBudget_ReturnsBadRequest()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
        _rasterStore.ReadClippedBandVectorsAsync(
                Arg.Any<int>(), Arg.Any<long[]>(), Arg.Any<RasterMergeStrategy>(),
                Arg.Any<byte[]>(), Arg.Any<int?>(), Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new RasterBandVectorSet
            {
                Bands = [1],
                Pixels = Array.Empty<double[]>(),
                ExceededPixelBudget = true,
                BoundingPixelCount = 99_999_999,
            });

        var context = CreateImageServerContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["classDescriptions"] = TwoClassDescriptions,
        };

        var result = await _handler.ComputeAsync(context, 1, values, CancellationToken.None);

        // The over-budget AOI is rejected as a 400 (GeoServices code in the response body).
        await AssertGeoServicesErrorAsync(context, result, 400);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_RenderingRule_ReturnsNotImplemented()
    {
        var context = CreateImageServerContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["classDescriptions"] = TwoClassDescriptions,
            ["renderingRule"] = """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}""",
        };

        var result = await _handler.ComputeAsync(context, 1, values, CancellationToken.None);

        // renderingRule is explicitly rejected (NotImplemented). The GeoServices error body
        // passes HTTP 501 through as code 501 (distinct from a 500 server fault).
        await AssertGeoServicesErrorAsync(context, result, 501);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeAsync_ClassWithoutGeometry_ReturnsBadRequest()
    {
        var context = CreateImageServerContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["classDescriptions"] = """{"classes":[{"id":1,"name":"veg"}]}""",
        };

        var result = await _handler.ComputeAsync(context, 1, values, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, 400);
    }

    private static DefaultHttpContext CreateImageServerContext()
        => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/_internal/computeClassStatistics");

    private static RasterInfo CreateTestRasterInfo() => ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 2);
}
