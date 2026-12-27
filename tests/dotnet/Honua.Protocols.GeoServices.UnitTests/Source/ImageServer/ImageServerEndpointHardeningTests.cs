// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerEndpointHardeningTests
{
    private const int LayerId = 1;
    private const string SingleClassDescriptions =
        """{"classes":[{"id":1,"name":"veg","geometry":{"rings":[[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}}]}""";

    [UnitTest]
    public async Task ComputeTiePoints_MaskedObjectId_RejectsRasterId()
    {
        var (graph, rasterStore, masks) = CreateMaskedRasterFixture();
        var context = CreateContextWithMasks(graph, masks);
        var handler = new ImageServerComputeTiePointsHandler(rasterStore, NullLogger<ImageServerComputeTiePointsHandler>.Instance);

        using var doc = await ExecuteJsonAsync(
            context, await handler.ComputeTiePointsAsync(context, LayerId, Values(("rasterId", "10")), CancellationToken.None));

        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task ComputePixelLocation_MaskedObjectId_RejectsRasterId()
    {
        var (graph, rasterStore, masks) = CreateMaskedRasterFixture();
        var context = CreateContextWithMasks(graph, masks);
        var handler = new ImageServerCoordinateMetadataHandler(
            rasterStore, Substitute.For<IImageServerCatalogReader>(), NullLogger<ImageServerCoordinateMetadataHandler>.Instance);

        var result = await handler.ComputePixelLocationAsync(
            context, LayerId, Values(("geometries", """[{"x":0,"y":0}]"""), ("rasterId", "10")), CancellationToken.None);
        using var doc = await ExecuteJsonAsync(context, result);

        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task ComputeClassStatistics_MaskedObjectId_RejectsRasterIds()
    {
        var (graph, rasterStore, masks) = CreateMaskedRasterFixture();
        var context = CreateContextWithMasks(graph, masks);
        var handler = new ImageServerComputeClassStatisticsHandler(
            graph,
            rasterStore,
            new RasterClassStatisticsAnalyzer(rasterStore),
            Options.Create(new ImageServerClassStatisticsOptions()),
            NullLogger<ImageServerComputeClassStatisticsHandler>.Instance);

        var result = await handler.ComputeAsync(
            context, LayerId, Values(("classDescriptions", SingleClassDescriptions), ("rasterIds", "10")), CancellationToken.None);
        using var doc = await ExecuteJsonAsync(context, result);

        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task CalculateVolumeAsync_SkipsNonFinitePixelsAndRejectsOverflow()
    {
        var (handler, graph) = CreateVolumeFixture([[double.NaN], [10.0], [double.PositiveInfinity]]);
        var nanContext = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/calculateVolume",
            services =>
            {
                services.AddSingleton<IMetadataV2GraphProvider>(graph);
                services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
            });
        using var nanDoc = await ExecuteJsonAsync(
            nanContext, await handler.CalculateVolumeAsync(nanContext, LayerId, VolumeParams("0"), CancellationToken.None));
        nanDoc.RootElement.GetProperty("results")[0].GetProperty("area").GetDouble().Should().BeApproximately(100.0, 1e-6);

        var (overflowHandler, overflowGraph) = CreateVolumeFixture([[10.0]]);
        var overflowContext = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/calculateVolume",
            services =>
            {
                services.AddSingleton<IMetadataV2GraphProvider>(overflowGraph);
                services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
            });
        using var overflowDoc = await ExecuteJsonAsync(
            overflowContext, await overflowHandler.CalculateVolumeAsync(overflowContext, LayerId, VolumeParams("-1e308"), CancellationToken.None));
        overflowDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task IdentifyAsync_NonFiniteBandValues_AreOmittedFromProperties()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId, new AccessPolicy { AllowAnonymous = true });
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(2);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryRastersAsync(LayerId, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>()).Returns([raster]);
        rasterStore.IdentifyAsync(LayerId, raster.Id, Arg.Any<double>(), Arg.Any<double>(), Arg.Any<int?>(),
                Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new PixelValueResult
            {
                X = 0,
                Y = 0,
                HasData = true,
                Srid = 4326,
                BandValues = new Dictionary<int, object?> { [1] = double.NaN, [2] = float.PositiveInfinity, [3] = 42.5 },
            });

        var handler = new ImageServerIdentifyHandler(
            graph, rasterStore, Substitute.For<IZarrPointSliceReader>(), NullLogger<ImageServerIdentifyHandler>.Instance);
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/identify",
            services => services.AddSingleton(CreateMasks()));
        var result = await handler.IdentifyAsync(context, LayerId, new IdentifyRequest { Geometry = "0,0", Sr = "4326", F = "json" });
        using var doc = await ExecuteJsonAsync(context, result);

        var properties = doc.RootElement.GetProperty("properties");
        properties.TryGetProperty("Band_1", out _).Should().BeFalse();
        properties.TryGetProperty("Band_2", out _).Should().BeFalse();
        properties.GetProperty("Band_3").GetDouble().Should().Be(42.5);
    }

    [UnitTest]
    public void SoapTryReadKeyPropertiesBands_NonFiniteScalar_ReturnsBadRequest()
    {
        var operation = XElement.Parse("""
            <GetKeyPropertiesX xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <RenderingRule><FunctionName>Stretch</FunctionName><Arguments>
                <PropertySetProperty><Key>NumberOfStandardDeviations</Key><Value xsi:type="xsd:double">NaN</Value></PropertySetProperty>
              </Arguments></RenderingRule>
            </GetKeyPropertiesX>
            """);

        var ok = ImageServerSoapEndpoints.TryReadKeyPropertiesBands(operation, bandCount: 3, out _, out _, out var status);

        ok.Should().BeFalse();
        status.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task FindAndCatalogQuery_RejectInfiniteCoordinatesAndExcessObjectIds()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId, new AccessPolicy { AllowAnonymous = true });
        var reader = Substitute.For<IImageServerCatalogReader>();
        var findHandler = new ImageServerFindHandler(graph, reader, NullLogger<ImageServerFindHandler>.Instance);
        var findContext = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/find");
        using var infDoc = await ExecuteJsonAsync(
            findContext, await findHandler.FindAsync(findContext, LayerId, Values(("toGeometry", """{"x":1e400,"y":0}""")), CancellationToken.None));
        infDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);

        var tooManyIds = string.Join(",", Enumerable.Range(1, ImageServerRequestLimits.MaxRasterIds + 1));
        var queryContext = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/query");
        var queryHandler = new ImageServerCatalogQueryHandler(
            graph, reader, CreateMasks(), NullLogger<ImageServerCatalogQueryHandler>.Instance);
        using var queryDoc = await ExecuteJsonAsync(
            queryContext, await queryHandler.QueryCatalogAsync(queryContext, LayerId, Values(("objectIds", tooManyIds)), CancellationToken.None));
        queryDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task FindAsync_BatchesCoordinateTransformsPerSourceSrid()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId, new AccessPolicy { AllowAnonymous = true });
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(LayerId, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    new ImageServerCatalogItem { ObjectId = 1, Name = "a", PixelType = "8BUI", CenterX = 1, CenterY = 2, FootprintSrid = 4326 },
                    new ImageServerCatalogItem { ObjectId = 2, Name = "b", PixelType = "8BUI", CenterX = 3, CenterY = 4, FootprintSrid = 4326 },
                ],
                TotalCount = 2,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var transform = Substitute.For<ICoordinateTransformService>();
        transform.TransformPointsAsync(Arg.Any<double[]>(), Arg.Any<double[]>(), 4326, 3857, Arg.Any<CancellationToken>())
            .Returns(true);
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/find",
            services =>
            {
                services.AddSingleton(CreateMasks());
                services.AddSingleton(transform);
            });
        var handler = new ImageServerFindHandler(graph, reader, NullLogger<ImageServerFindHandler>.Instance);

        await handler.FindAsync(
            context, LayerId, Values(("toGeometry", """{"x":0,"y":0,"spatialReference":{"wkid":3857}}""")), CancellationToken.None);

        await transform.Received(1).TransformPointsAsync(
            Arg.Is<double[]>(xs => xs.Length == 2), Arg.Is<double[]>(ys => ys.Length == 2), 4326, 3857, Arg.Any<CancellationToken>());
        await transform.DidNotReceive().TransformPointAsync(
            Arg.Any<double>(), Arg.Any<double>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private static (TestMetadataV2GraphProvider Graph, IRasterStore Store, IFieldMaskSource Masks) CreateMaskedRasterFixture()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId, new AccessPolicy { AllowAnonymous = true });
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { Id = 10 };
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetPrimaryRasterInfoAsync(LayerId, Arg.Any<CancellationToken>()).Returns(raster);
        return (graph, rasterStore, CreateMasks("OBJECTID"));
    }

    private static DefaultHttpContext CreateContextWithMasks(TestMetadataV2GraphProvider graph, IFieldMaskSource masks)
        => ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer",
            services =>
            {
                services.AddSingleton<IMetadataV2GraphProvider>(graph);
                services.AddSingleton(masks);
            });

    private static (ImageServerCalculateVolumeHandler Handler, TestMetadataV2GraphProvider Graph) CreateVolumeFixture(double[][] pixels)
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId, new AccessPolicy { AllowAnonymous = true });
        var primary = ImageServerTestFixtures.CreateSmallRasterInfo(1) with
        {
            Id = 10,
            Srid = 3857,
            GeoTransform = [0, 10, 0, 0, 0, -10],
            SensorMetadata = new RasterSensorMetadata { RasterDataId = 10, DemSource = "1" },
        };
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetPrimaryRasterInfoAsync(LayerId, Arg.Any<CancellationToken>()).Returns(primary);
        rasterStore.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata> { [10] = primary.SensorMetadata! });
        rasterStore.QueryRastersAsync(LayerId, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>()).Returns([primary]);
        rasterStore.ReadClippedBandVectorsAsync(
                LayerId, Arg.Any<long[]>(), Arg.Any<RasterMergeStrategy>(), Arg.Any<byte[]>(), Arg.Any<int?>(),
                Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new RasterBandVectorSet { Bands = [1], Pixels = pixels, BoundingPixelCount = pixels.Length });
        var handler = new ImageServerCalculateVolumeHandler(
            rasterStore, Options.Create(new ImageServerCalculateVolumeOptions()), NullLogger<ImageServerCalculateVolumeHandler>.Instance);
        return (handler, graph);
    }

    private static Dictionary<string, StringValues> VolumeParams(string constantZ)
        => Values(
            ("geometries", """[{"xmin":0,"ymin":0,"xmax":10,"ymax":10}]"""),
            ("geometryType", "esriGeometryEnvelope"),
            ("baseType", "0"),
            ("constantZ", constantZ));

    private static IFieldMaskSource CreateMasks(params string[] fields)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(fields));
        return masks;
    }

    private static Dictionary<string, StringValues> Values(params (string Key, string Value)[] pairs)
    {
        var dict = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
        {
            dict[key] = value;
        }

        return dict;
    }

    private static async Task<JsonDocument> ExecuteJsonAsync(DefaultHttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }
}
