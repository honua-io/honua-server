// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerAndLegendWave4Tests
{
    private static readonly int[] ExpectedDeduplicatedBands = [1, 3];

    [UnitTest]
    public async Task ComputeStatisticsHistograms_DuplicateRasterAndBandIds_DeduplicatesBeforeStoreCalls()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 3);
        rasterStore.GetRasterInfoAsync(1, 100, Arg.Any<CancellationToken>()).Returns(raster);
        rasterStore.GetClippedStatisticsAsync(
                1, 100, Arg.Any<byte[]>(), Arg.Any<int?>(), Arg.Any<int[]?>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns([new RasterStatistics { Band = 1, MeanValue = 10 }, new RasterStatistics { Band = 3, MeanValue = 30 }]);
        rasterStore.GetClippedHistogramsAsync(
                1, 100, Arg.Any<byte[]>(), Arg.Any<int?>(), Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns([
                new RasterHistogram { Band = 1, BinCount = 1, Min = 0, Max = 255, Counts = [1L] },
                new RasterHistogram { Band = 3, BinCount = 1, Min = 0, Max = 255, Counts = [2L] }
            ]);

        var handler = new ImageServerStatisticsHistogramsHandler(
            graphProvider, rasterStore, NullLogger<ImageServerStatisticsHistogramsHandler>.Instance);
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/computeStatisticsHistograms");
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["rasterIds"] = string.Join(',', Enumerable.Repeat(100, 100)),
            ["bandIds"] = string.Join(',', Enumerable.Repeat(0, 20).Concat(Enumerable.Repeat(2, 20))),
            ["geometry"] = """{"xmin":-1,"ymin":-1,"xmax":1,"ymax":1,"spatialReference":{"wkid":4326}}""",
            ["geometryType"] = "esriGeometryEnvelope"
        };

        var result = await handler.ComputeAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        await rasterStore.Received(1).GetRasterInfoAsync(1, 100, Arg.Any<CancellationToken>());
        await rasterStore.Received(1).GetClippedStatisticsAsync(
            1,
            100,
            Arg.Any<byte[]>(),
            Arg.Any<int?>(),
            Arg.Is<int[]?>(bands => bands != null && bands.SequenceEqual(ExpectedDeduplicatedBands)),
            Arg.Any<RasterIdentifyRendering?>(),
            Arg.Any<CancellationToken>());
        await rasterStore.Received(1).GetClippedHistogramsAsync(
            1,
            100,
            Arg.Any<byte[]>(),
            Arg.Any<int?>(),
            Arg.Is<int[]?>(bands => bands != null && bands.SequenceEqual(ExpectedDeduplicatedBands)),
            Arg.Any<int>(),
            Arg.Any<RasterIdentifyRendering?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ComputeStatisticsHistograms_DistinctRasterIdsExceedingMaxSources_RejectsBeforeAnyLookup()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions());
        var handler = new ImageServerStatisticsHistogramsHandler(
            graphProvider, rasterStore, NullLogger<ImageServerStatisticsHistogramsHandler>.Instance);
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/computeStatisticsHistograms",
            services => services.AddSingleton<IRasterAdmissionPolicy>(policy));
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["rasterIds"] = string.Join(',', Enumerable.Range(1, RasterAdmissionOptions.DefaultMaxSources + 1)),
            ["geometry"] = """{"xmin":-1,"ymin":-1,"xmax":1,"ymax":1,"spatialReference":{"wkid":4326}}""",
            ["geometryType"] = "esriGeometryEnvelope"
        };

        var result = await handler.ComputeAsync(context, 1, values, CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(
            context, result, StatusCodes.Status413PayloadTooLarge);
        await rasterStore.DidNotReceiveWithAnyArgs().GetRasterInfoAsync(default, default, default);
    }

    [UnitTest]
    public async Task ComputeStatisticsHistograms_SaturatedHeavyWorkGate_ShedsAndReleasesRasterAdmissionSlot()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1);
        rasterStore.GetRasterInfoAsync(1, 100, Arg.Any<CancellationToken>()).Returns(raster);

        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxConcurrentGlobal = 1,
            MaxConcurrentPerTenant = 1
        });
        using var heavyGate = new HeavyWorkAdmissionGate(new HeavyWorkAdmissionOptions
        {
            Enabled = true,
            MaxConcurrentOperations = 1,
            AcquireTimeoutMs = 0
        });
        using var heldHeavyLease = await heavyGate.TryAcquireAsync("occupy", CancellationToken.None);
        heldHeavyLease.IsAdmitted.Should().BeTrue();

        var handler = new ImageServerStatisticsHistogramsHandler(
            graphProvider, rasterStore, NullLogger<ImageServerStatisticsHistogramsHandler>.Instance);
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/computeStatisticsHistograms",
            services =>
            {
                services.AddSingleton<IRasterAdmissionPolicy>(policy);
                services.AddSingleton(heavyGate);
            });
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["rasterIds"] = "100",
            ["geometry"] = """{"xmin":-1,"ymin":-1,"xmax":1,"ymax":1,"spatialReference":{"wkid":4326}}""",
            ["geometryType"] = "esriGeometryEnvelope"
        };

        var result = await handler.ComputeAsync(context, 1, values, CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(
            context, result, StatusCodes.Status503ServiceUnavailable);
        await rasterStore.DidNotReceiveWithAnyArgs()
            .GetClippedStatisticsAsync(default, default, default!, default, default, default, default);

        using var followUp = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.ImageServer,
            Operation = "compute-statistics-histograms",
            OutputCells = 1,
            Sources = 1,
            Bands = 1,
            DecodedBytes = 4
        });
        followUp.IsAdmitted.Should().BeTrue("the prior raster admission slot must be released when heavy-work admission sheds");
    }

    [UnitTest]
    public void MapServerLegend_DynamicLayerEntryLimits_RejectPerLayerAndPerRequestAmplification()
    {
        var excessiveSingleLayer = BuildUniqueValueDrawingInfo(MapServerEndpoints.MaxLegendEntriesPerLayer + 1);
        MapServerEndpoints.TryValidateDynamicLayerLegendLimits([excessiveSingleLayer], out var perLayerError)
            .Should().BeFalse();
        perLayerError.Should().Contain(MapServerEndpoints.MaxLegendEntriesPerLayer.ToString(CultureInfo.InvariantCulture));

        var validLayer = BuildUniqueValueDrawingInfo(60);
        MapServerEndpoints.TryValidateDynamicLayerLegendLimits(
                [validLayer, validLayer, validLayer, validLayer, validLayer],
                out var perRequestError)
            .Should().BeFalse();
        perRequestError.Should().Contain(MapServerEndpoints.MaxLegendEntriesPerRequest.ToString(CultureInfo.InvariantCulture));

        var smallLayer = BuildUniqueValueDrawingInfo(3);
        MapServerEndpoints.TryValidateDynamicLayerLegendLimits([smallLayer, smallLayer], out var okError)
            .Should().BeTrue();
        okError.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("""{"mosaicMethod":"esriMosaicAttribute"}""", "AcquisitionDate")]
    [InlineData("""{"mosaicMethod":"esriMosaicAttribute","sortField":"acquisition_date"}""", "AcquisitionDate")]
    [InlineData("""{"mosaicMethod":"esriMosaicAttribute","sortField":"created_at"}""", "AcquisitionDate")]
    [InlineData("""{"mosaicMethod":"esriMosaicAttribute","sortField":"num_bands"}""", "BandCount")]
    [InlineData("""{"mosaicMethod":"esriMosaicAttribute","sortField":"columns"}""", "Width")]
    [InlineData("""{"mosaicMethod":"esriMosaicAttribute","sortField":"rows"}""", "Height")]
    [InlineData("""{"mosaicMethod":"esriMosaicAttribute","sortField":"wkid"}""", "SRID")]
    public async Task Identify_MaskedCatalogFieldViaDefaultOrAliasSortField_ReturnsBadRequest(
        string mosaicRuleJson,
        string maskedField)
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var handler = new ImageServerIdentifyHandler(
            graphProvider,
            rasterStore,
            Substitute.For<IZarrPointSliceReader>(),
            NullLogger<ImageServerIdentifyHandler>.Instance);
        var context = CreateContextWithMasks("/rest/services/1/ImageServer/identify", [maskedField]);

        var result = await handler.IdentifyAsync(context, 1, new IdentifyRequest
        {
            Geometry = "0,0",
            Sr = "4326",
            MosaicRule = mosaicRuleJson,
            F = "json"
        }, CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await rasterStore.DidNotReceiveWithAnyArgs().QueryRastersAsync(default, default!, default);
    }

    [UnitTest]
    public async Task ImageServerHandlers_MaskedCatalogTimeAndMosaicSort_RejectBeforeQueryingStore()
    {
        var graphProvider = BuildAnonymousGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();

        var exportHandler = new ImageServerExportHandler(
            graphProvider,
            new ImageServerExportBackend(rasterStore, Substitute.For<IZarrRasterSliceReader>()),
            Substitute.For<ITemporaryFileService>(),
            NullLogger<ImageServerExportHandler>.Instance);
        var exportContext = CreateContextWithMasks("/rest/services/1/ImageServer/exportImage", ["AcquisitionDate"]);
        var exportResult = await exportHandler.ExportImageAsync(exportContext, 1, new ExportImageRequest
        {
            Bbox = "-1,-1,1,1",
            Size = "64,64",
            Format = "png",
            Time = "1700000000000",
            F = "json"
        }, CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(exportContext, exportResult, StatusCodes.Status400BadRequest);

        var exportAliasContext = CreateContextWithMasks("/rest/services/1/ImageServer/exportImage", ["BandCount"]);
        var exportAliasResult = await exportHandler.ExportImageAsync(exportAliasContext, 1, new ExportImageRequest
        {
            Bbox = "-1,-1,1,1",
            Size = "64,64",
            Format = "png",
            MosaicRule = """{"mosaicMethod":"esriMosaicAttribute","sortField":"num_bands"}""",
            F = "json"
        }, CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(exportAliasContext, exportAliasResult, StatusCodes.Status400BadRequest);

        var samplesHandler = new ImageServerSamplesHandler(
            graphProvider,
            rasterStore,
            Substitute.For<IZarrPointSliceReader>(),
            NullLogger<ImageServerSamplesHandler>.Instance);
        var samplesContext = CreateContextWithMasks("/rest/services/1/ImageServer/getSamples", ["Width"]);
        var samplesResult = await samplesHandler.GetSamplesAsync(
            samplesContext,
            1,
            new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                ["geometry"] = "0,0",
                ["mosaicRule"] = """{"mosaicMethod":"esriMosaicAttribute","sortField":"columns"}"""
            },
            CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(samplesContext, samplesResult, StatusCodes.Status400BadRequest);

        var statsHandler = new ImageServerStatisticsHistogramsHandler(
            graphProvider, rasterStore, NullLogger<ImageServerStatisticsHistogramsHandler>.Instance);
        var statsContext = CreateContextWithMasks("/rest/services/1/ImageServer/computeStatisticsHistograms", ["AcquisitionDate"]);
        var statsResult = await statsHandler.ComputeAsync(
            statsContext,
            1,
            new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                ["geometry"] = """{"xmin":-1,"ymin":-1,"xmax":1,"ymax":1,"spatialReference":{"wkid":4326}}""",
                ["geometryType"] = "esriGeometryEnvelope",
                ["mosaicRule"] = """{"mosaicMethod":"esriMosaicAttribute"}"""
            },
            CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(statsContext, statsResult, StatusCodes.Status400BadRequest);

        var classStatsHandler = new ImageServerComputeClassStatisticsHandler(
            graphProvider,
            rasterStore,
            new RasterClassStatisticsAnalyzer(rasterStore),
            Options.Create(new ImageServerClassStatisticsOptions()),
            NullLogger<ImageServerComputeClassStatisticsHandler>.Instance);
        var classStatsContext = CreateContextWithMasks("/rest/services/1/ImageServer/computeClassStatistics", ["AcquisitionDate"]);
        var classStatsResult = await classStatsHandler.ComputeAsync(
            classStatsContext,
            1,
            new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                ["classDescriptions"] = """{"classes":[{"id":1,"name":"water","geometry":{"rings":[[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}}]}""",
                ["time"] = "1700000000000"
            },
            CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(classStatsContext, classStatsResult, StatusCodes.Status400BadRequest);

        var tileHandler = new ImageServerTileHandler(
            graphProvider, rasterStore, NullLogger<ImageServerTileHandler>.Instance);
        var tileContext = CreateContextWithMasks("/rest/services/1/ImageServer/tile/0/0/0", ["AcquisitionDate"]);
        tileContext.Request.QueryString = new QueryString("?time=1700000000000");
        var tileResult = await tileHandler.GetImageTileAsync(tileContext, 1, 0, 0, 0, "png", cancellationToken: CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(tileContext, tileResult, StatusCodes.Status400BadRequest);

        var exportTilesHandler = new ImageServerExportTilesHandler(
            graphProvider, rasterStore, NullLogger<ImageServerExportTilesHandler>.Instance);
        var exportTilesContext = CreateContextWithMasks("/rest/services/1/ImageServer/estimateExportTilesSize", ["AcquisitionDate"]);
        var exportTilesResult = await exportTilesHandler.EstimateAsync(
            exportTilesContext,
            1,
            new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                ["format"] = "png",
                ["time"] = "1700000000000"
            },
            CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(exportTilesContext, exportTilesResult, StatusCodes.Status400BadRequest);

        await rasterStore.DidNotReceiveWithAnyArgs().QueryRastersAsync(default, default!, default);
    }

    [UnitTest]
    public async Task ExportImage_MosaicExceedingMaxSourcesOrMaxDbReadBytes_RejectsWith413BeforeExport()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var rasters = Enumerable.Range(1, RasterAdmissionOptions.DefaultMaxSources + 1)
            .Select(id => CreateRaster(id, bandCount: 3, pixelType: "8BUI"))
            .ToArray();
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(rasters);

        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions());
        var exportHandler = new ImageServerExportHandler(
            graphProvider,
            new ImageServerExportBackend(rasterStore, Substitute.For<IZarrRasterSliceReader>()),
            Substitute.For<ITemporaryFileService>(),
            NullLogger<ImageServerExportHandler>.Instance);
        var context = CreateAuthorizedContext(
            "/rest/services/1/ImageServer/exportImage",
            services => services.AddSingleton<IRasterAdmissionPolicy>(policy));

        var result = await exportHandler.ExportImageAsync(context, 1, new ExportImageRequest
        {
            Bbox = "-1,-1,1,1",
            Size = "64,64",
            Format = "png",
            F = "json"
        }, CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(
            context, result, StatusCodes.Status413PayloadTooLarge);
        await rasterStore.DidNotReceiveWithAnyArgs()
            .ExportMosaicAsync(default, default!, default, default!, default, default, default);

        // Also verify maxDbReadBytes with 4 x 512x512 x 4-band 64BF rasters (32 MiB > 16 MiB).
        var float64Rasters = Enumerable.Range(1, 4)
            .Select(id => CreateRaster(id, bandCount: 4, pixelType: "64BF"))
            .ToArray();
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(float64Rasters);
        var tightPolicy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxDbReadBytes = 16L * 1024L * 1024L
        });
        var float64Context = CreateAuthorizedContext(
            "/rest/services/1/ImageServer/exportImage",
            services => services.AddSingleton<IRasterAdmissionPolicy>(tightPolicy));

        var float64Result = await exportHandler.ExportImageAsync(float64Context, 1, new ExportImageRequest
        {
            Bbox = "-1,-1,1,1",
            Size = "512,512",
            Format = "png",
            F = "json"
        }, CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(
            float64Context, float64Result, StatusCodes.Status413PayloadTooLarge);
        await rasterStore.DidNotReceiveWithAnyArgs()
            .ExportMosaicAsync(default, default!, default, default!, default, default, default);
    }

    private static DefaultHttpContext CreateAuthorizedContext(
        string path,
        Action<IServiceCollection>? configureServices = null)
    {
        var licenseService = Substitute.For<ILicenseEntitlementService>();
        licenseService.CheckEntitlement(Arg.Any<string>())
            .Returns(call => new LicenseEntitlementDecision(
                call.Arg<string>(),
                IsActive: true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                RequiredEdition: null,
                UpgradeMessage: string.Empty));

        var context = ImageServerTestFixtures.CreateContext(
            path,
            services =>
            {
                services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
                services.AddSingleton(licenseService);
                configureServices?.Invoke(services);
            });
        context.User = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
        return context;
    }

    private static DefaultHttpContext CreateContextWithMasks(string path, ImmutableArray<string> maskedFields)
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(maskedFields);
        return CreateAuthorizedContext(path, services => services.AddSingleton(maskSource));
    }

    private static TestMetadataV2GraphProvider BuildAnonymousGraphWithLayer(int layerIndex)
        => new TestMetadataV2GraphBuilder()
            .AddResource(
                $"resource-{layerIndex}",
                "test-layer",
                MetadataV2ObjectType.RasterDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding(
                $"binding-{layerIndex}",
                $"resource-{layerIndex}",
                $"rasters:{layerIndex}",
                storageLayerId: layerIndex)
            .AddService(
                $"service-{layerIndex}",
                $"image-svc-{layerIndex}",
                protocols: [ServiceProtocols.ImageServer],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication(
                $"publication-{layerIndex}",
                $"service-{layerIndex}",
                $"resource-{layerIndex}",
                layerIndex: layerIndex,
                serviceLocalId: "test-layer",
                storageBindingId: $"binding-{layerIndex}",
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();

    private static RasterInfo CreateRaster(long id, int bandCount, string pixelType) => new()
    {
        Id = id,
        LayerId = 1,
        Name = $"raster-{id}",
        Width = 512,
        Height = 512,
        BandCount = bandCount,
        PixelType = pixelType,
        Srid = 4326,
        GeoTransform = [0, 1, 0, 0, 0, -1],
        Extent = new RasterExtent { XMin = -1, YMin = -1, XMax = 1, YMax = 1, Srid = 4326 },
        CreatedAt = DateTime.UtcNow
    };

    private static string BuildUniqueValueDrawingInfo(int classCount)
    {
        var entries = Enumerable.Range(0, classCount)
            .Select(i => $$$"""{"value":"{{{i.ToString(CultureInfo.InvariantCulture)}}}","label":"C{{{i.ToString(CultureInfo.InvariantCulture)}}}","symbol":{"type":"esriSFS","style":"esriSFSSolid","color":[255,0,0,255]}}""");
        return $$$"""{"renderer":{"type":"uniqueValue","field1":"cat","uniqueValueInfos":[{{{string.Join(',', entries)}}}]}}""";
    }
}
