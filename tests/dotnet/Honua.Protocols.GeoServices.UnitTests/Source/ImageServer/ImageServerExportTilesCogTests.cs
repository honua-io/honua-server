// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Protocols.GeoServices.ImageServer.Tiles;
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
public sealed class ImageServerExportTilesCogTests
{
    private static readonly RasterExtent CogExtent = new()
    {
        XMin = -20037508.342789244,
        YMin = -20037508.342789244,
        XMax = 20037508.342789244,
        YMax = 20037508.342789244,
        Srid = 3857,
    };

    private static readonly byte[] TinyPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82,
    ];

    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ICogStore _cogStore = Substitute.For<ICogStore>();
    private readonly ICogTileResolver _tileResolver = Substitute.For<ICogTileResolver>();
    private readonly ICloudFileStorage _storage = Substitute.For<ICloudFileStorage>();

    public ImageServerExportTilesCogTests()
    {
        _rasterStore.QueryRastersAsync(default, default, default).ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([CreateCogRegistration()]);
        _tileResolver.GetTileForLayerAsync(
                Arg.Is<CogLayerTileRequest>(tile => tile.LayerId == 1 && tile.Format == RasterFormat.PNG), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(
                new RasterResult { Data = TinyPng, ContentType = "image/png", Width = 1, Height = 1 },
                EditionGateHit: false));
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportTilesAsync_CogOnlyLayer_PackagesCogTiles()
    {
        byte[]? uploadedArchive = null;
        ConfigureArchiveUpload(bytes => uploadedArchive = bytes);
        var handler = new ImageServerExportTilesHandler(
            _graphProvider, _rasterStore, NullLogger<ImageServerExportTilesHandler>.Instance, _storage);

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["format"] = "png",
            ["levels"] = "0",
            ["exportExtent"] = "-180,-85,180,85",
        };

        var result = await handler.ExportTilesAsync(CreateContext(), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerExportTilesResponse>>().Which;
        json.Value!.TileCount.Should().Be(1);
        uploadedArchive.Should().NotBeNull();
        using var zip = new ZipArchive(new MemoryStream(uploadedArchive!), ZipArchiveMode.Read);
        zip.Entries.Select(e => e.FullName).Should().Contain("0/0/0.png");
    }

    private void ConfigureArchiveUpload(Action<byte[]> onUploaded)
    {
        _storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var req = call.Arg<FileUploadRequest>();
                using var copy = new MemoryStream();
                req.Content.CopyTo(copy);
                var bytes = copy.ToArray();
                onUploaded(bytes);
                return UploadResult.CreateSuccess(new CloudFile
                {
                    FileId = "file-1",
                    FileName = req.FileName,
                    StoragePath = $"imageserver/export-tiles/{req.FileName}",
                    ContentType = req.ContentType,
                    SizeBytes = bytes.Length,
                    UploadedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    Provider = CloudStorageProvider.Local,
                });
            });
        _storage.GetPresignedUrlAsync("file-1", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns("https://example.test/file-1.zip");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportTilesAsync_CogOnlyLayerWithoutEntitlement_ReturnsPaymentRequired()
    {
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement(ImageServerCogRasters.Entitlement).Returns(new LicenseEntitlementDecision(
            ImageServerCogRasters.Entitlement, false, default, default, RequiredEdition: null, UpgradeMessage: "not active"));

        var handler = new ImageServerExportTilesHandler(
            _graphProvider,
            _rasterStore,
            NullLogger<ImageServerExportTilesHandler>.Instance,
            _storage);

        var context = CreateContext(services => services.AddSingleton(licensing));
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["format"] = "png",
            ["levels"] = "0",
            ["exportExtent"] = "-180,-85,180,85",
        };

        var result = await handler.ExportTilesAsync(context, 1, values, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status402PaymentRequired);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportTilesAsync_CogOnlyLayerWithNonDefaultMosaicRule_ReturnsNotImplemented()
    {
        var handler = new ImageServerExportTilesHandler(
            _graphProvider, _rasterStore, NullLogger<ImageServerExportTilesHandler>.Instance, _storage);
        var context = CreateContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["format"] = "png",
            ["levels"] = "0",
            ["exportExtent"] = "-180,-85,180,85",
            ["mosaicRule"] = """{"mosaicOperation":"MT_MEAN"}""",
        };

        var result = await handler.ExportTilesAsync(context, 1, values, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
    }

    // protects=an export never omits tiles the server refused to render; fails_when=the package is stored without them;
    // no_claim=tiles the COG does not cover, which are still skipped.
    [UnitTheory]
    [Operation(Operations.Export)]
    [InlineData(false, StatusCodes.Status400BadRequest, "raster_budget_exceeded")]
    [InlineData(true, StatusCodes.Status503ServiceUnavailable, "could not be read")]
    public async Task ExportTilesAsync_RefusedOrUnreadableCogTile_FailsInsteadOfPackagingAGap(bool readFailed, int status, string message)
    {
        _tileResolver.GetTileForLayerAsync(Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(null, false)
            {
                ReadFailed = readFailed,
                Failure = readFailed ? null : new CogTileFailure(CogTileFailureReason.BudgetExceeded, "Build overviews."),
            });
        var handler = new ImageServerExportTilesHandler(
            _graphProvider, _rasterStore, NullLogger<ImageServerExportTilesHandler>.Instance, _storage);
        var context = CreateContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["format"] = "png",
            ["levels"] = "0",
            ["exportExtent"] = "-180,-85,180,85",
        };

        var result = await handler.ExportTilesAsync(context, 1, values, CancellationToken.None);

        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        System.Text.Encoding.UTF8.GetString(body.ToArray()).Should().Contain($"\"code\":{status}").And.Contain(message);
        await _storage.DidNotReceive().UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ProduceAsync_CogOnlyLayer_PackagesCogTiles()
    {
        var producer = CreateProducer();
        var plan = await CreateDurablePlanAsync("Newest", null);

        await using var output = new MemoryStream();
        await producer.ProduceAsync(plan, output, CancellationToken.None);

        output.Length.Should().BeGreaterThan(0);
        await _tileResolver.Received().GetTileForLayerAsync(
            new CogLayerTileRequest { LayerId = 1, Level = 0, Row = 0, Col = 0, Format = RasterFormat.PNG }, Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [Operation(Operations.Export)]
    [InlineData("{not-json", StatusCodes.Status400BadRequest)]
    [InlineData("""{"mosaicMethod":"esriMosaicLockRaster"}""", StatusCodes.Status400BadRequest)]
    [InlineData("""{"mosaicMethod":"esriMosaicCenter"}""", StatusCodes.Status501NotImplemented)]
    [InlineData("""{"mosaicMethod":"esriMosaicSeamline"}""", StatusCodes.Status501NotImplemented)]
    [InlineData("""{"mosaicOperation":"MT_BLEND"}""", StatusCodes.Status501NotImplemented)]
    public async Task ExportTilesAsync_NonCogInvalidOrUnsupportedMosaicRule_RejectsSyncAndDurable(string mosaicRule, int expectedStatus)
    {
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(Array.Empty<CogRegistration>());
        var jobService = Substitute.For<ITileExportJobService>();
        var handler = new ImageServerExportTilesHandler(
            _graphProvider, _rasterStore, NullLogger<ImageServerExportTilesHandler>.Instance, _storage, jobService);

        var syncContext = CreateContext();
        var syncValues = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["format"] = "png",
            ["levels"] = "0",
            ["exportExtent"] = "-180,-85,180,85",
            ["mosaicRule"] = mosaicRule,
        };
        var syncResult = await handler.ExportTilesAsync(syncContext, 1, syncValues, CancellationToken.None);
        await AssertGeoServicesErrorAsync(syncContext, syncResult, expectedStatus);

        var durableContext = CreateContext();
        var durableValues = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["storageFormatType"] = ImageServerExportTilesHandler.CompactV2StorageMode,
            ["format"] = "png",
            ["levels"] = "0,1",
            ["exportExtent"] = "-180,-85,180,85",
            ["mosaicRule"] = mosaicRule,
        };
        var durableResult = await handler.ExportTilesAsync(durableContext, 1, durableValues, CancellationToken.None);
        await AssertGeoServicesErrorAsync(durableContext, durableResult, expectedStatus);
        await jobService.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default, default, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportTilesAsync_NonCogLockRaster_ExportsOnlyLockedRasterAndDropsTimeFilter()
    {
        ConfigureNonCogLockedRasters();
        ConfigureArchiveUpload(_ => { });
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement("raster.temporal-mosaic").Returns(new LicenseEntitlementDecision(
            "raster.temporal-mosaic", true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var handler = new ImageServerExportTilesHandler(
            _graphProvider, _rasterStore, NullLogger<ImageServerExportTilesHandler>.Instance, _storage);

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["format"] = "png",
            ["levels"] = "0",
            ["exportExtent"] = "-180,-85,180,85",
            ["time"] = "1700000000000",
            ["mosaicRule"] = """{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[101]}""",
        };

        var result = await handler.ExportTilesAsync(
            CreateContext(services => services.AddSingleton(licensing)), 1, values, CancellationToken.None);

        result.Should().BeOfType<JsonHttpResult<ImageServerExportTilesResponse>>().Which.Value!.TileCount.Should().Be(1);
        await _rasterStore.Received().QueryRastersAsync(
            1,
            Arg.Is<RasterSelectionQuery>(q => q.Timestamp == null && q.TimeStart == null),
            Arg.Any<CancellationToken>());
        await _rasterStore.Received().GetImageTileAsync(1, 101, 0, 0, 0, RasterFormat.PNG, Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceiveWithAnyArgs().GetMosaicImageTileAsync(default, default!, default, default, default, default, default, default);
        await _rasterStore.DidNotReceiveWithAnyArgs().GetMosaicImageTileAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ProduceAsync_NonCogLockRaster_ExportsOnlyLockedRasterAndDropsTimeFilter()
    {
        ConfigureNonCogLockedRasters();
        var producer = CreateProducer();
        var plan = await CreateDurablePlanAsync("""{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[101]}""", "1700000000000");

        await using var output = new MemoryStream();
        await producer.ProduceAsync(plan, output, CancellationToken.None);

        output.Length.Should().BeGreaterThan(0);
        await _rasterStore.Received().QueryRastersAsync(
            1,
            Arg.Is<RasterSelectionQuery>(q => q.Timestamp == null && q.TimeStart == null),
            Arg.Any<CancellationToken>());
        await _rasterStore.Received().GetImageTileAsync(1, 101, 0, 0, 0, RasterFormat.PNG, Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceiveWithAnyArgs().GetMosaicImageTileAsync(default, default!, default, default, default, default, default, default);
        await _rasterStore.DidNotReceiveWithAnyArgs().GetMosaicImageTileAsync(default, default);
    }

    public sealed record MosaicOrderingCase(string MosaicRule, RasterMosaicTileRequest ExpectedTile);

    public static TheoryData<MosaicOrderingCase> MosaicOrderingCases => new()
    {
        new MosaicOrderingCase(
            """{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[102,101]}""",
            new() { LayerId = 1, RasterIds = [102, 101], Ordering = RasterMosaicOrdering.LockOrder }),
        new MosaicOrderingCase(
            """{"mosaicMethod":"esriMosaicNorthwest"}""",
            new() { LayerId = 1, RasterIds = [101, 102], Ordering = RasterMosaicOrdering.Northwest }),
        new MosaicOrderingCase(
            """{"mosaicMethod":"esriMosaicNadir"}""",
            new() { LayerId = 1, RasterIds = [101, 102], Ordering = RasterMosaicOrdering.Nadir }),
        new MosaicOrderingCase(
            """{"mosaicMethod":"esriMosaicAttribute","sortField":"OBJECTID","ascending":true}""",
            new()
            {
                LayerId = 1,
                RasterIds = [101, 102],
                Ordering = RasterMosaicOrdering.Attribute,
                AttributeSort = new RasterMosaicAttributeSort("id", Ascending: true),
            }),
    };

    [UnitTheory]
    [Operation(Operations.Export)]
    [MemberData(nameof(MosaicOrderingCases))]
    public async Task ExportTiles_NonCogOverlappingRasters_CompositesInMosaicRuleOrder(MosaicOrderingCase ordering)
    {
        ConfigureNonCogLockedRasters();
        ConfigureArchiveUpload(_ => { });
        var compositedTiles = new List<RasterMosaicTileRequest>();
        _rasterStore.GetMosaicImageTileAsync(Arg.Do<RasterMosaicTileRequest>(compositedTiles.Add), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = TinyPng, ContentType = "image/png", Width = 1, Height = 1 });

        var handler = new ImageServerExportTilesHandler(
            _graphProvider, _rasterStore, NullLogger<ImageServerExportTilesHandler>.Instance, _storage);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["format"] = "png",
            ["levels"] = "0",
            ["exportExtent"] = "-180,-85,180,85",
            ["mosaicRule"] = ordering.MosaicRule,
        };
        await handler.ExportTilesAsync(CreateContext(), 1, values, CancellationToken.None);
        AssertCompositedInOrder(compositedTiles, ordering.ExpectedTile);

        compositedTiles.Clear();
        await using var output = new MemoryStream();
        await CreateProducer().ProduceAsync(await CreateDurablePlanAsync(ordering.MosaicRule, null), output, CancellationToken.None);
        AssertCompositedInOrder(compositedTiles, ordering.ExpectedTile);
    }

    private static void AssertCompositedInOrder(List<RasterMosaicTileRequest> compositedTiles, RasterMosaicTileRequest expected)
    {
        compositedTiles.Should().NotBeEmpty();
        compositedTiles.Should().AllSatisfy(tile =>
        {
            tile.LayerId.Should().Be(expected.LayerId);
            tile.RasterIds.Should().Equal(expected.RasterIds);
            tile.Ordering.Should().Be(expected.Ordering);
            tile.AttributeSort.Should().Be(expected.AttributeSort);
        });
    }

    [UnitTheory]
    [Operation(Operations.Export)]
    [InlineData("{not-json", typeof(ArgumentException))]
    [InlineData("""{"mosaicMethod":"esriMosaicCenter"}""", typeof(NotSupportedException))]
    [InlineData("""{"mosaicMethod":"esriMosaicSeamline"}""", typeof(NotSupportedException))]
    public async Task ProduceAsync_NonCogInvalidOrUnsupportedMosaicRule_Throws(string mosaicRule, Type exceptionType)
    {
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(Array.Empty<CogRegistration>());
        var producer = CreateProducer();
        var plan = await CreateDurablePlanAsync(mosaicRule, null);

        await using var output = new MemoryStream();
        var act = async () => await producer.ProduceAsync(plan, output, CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(exceptionType);
    }

    private void ConfigureNonCogLockedRasters()
    {
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(Array.Empty<CogRegistration>());
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([StoredRaster(101), StoredRaster(102)]);
        _rasterStore.GetImageTileAsync(1, 101, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), RasterFormat.PNG, Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = TinyPng, ContentType = "image/png", Width = 1, Height = 1 });
    }

    private ImageServerTileExportProducer CreateProducer()
    {
        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(_graphProvider)
            .AddSingleton(_rasterStore)
            .AddSingleton(_cogStore)
            .AddSingleton(_tileResolver)
            .BuildServiceProvider();
        return new ImageServerTileExportProducer(services.GetRequiredService<IServiceScopeFactory>());
    }

    private async Task<TileExportJobPlan> CreateDurablePlanAsync(string mosaicRule, string? timeSelection)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(CancellationToken.None);
        return new TileExportJobPlan
        {
            SourceKind = TileExportSourceKind.Raster,
            ResourceId = "1",
            Source = new TileExportRasterSourceDescriptor(snapshot.Revision, "1", mosaicRule, timeSelection, "fp"),
            ZoomLevels = [0, 1],
            West = -180,
            South = -85,
            East = 180,
            North = 85,
            TileImageFormat = "PNG",
            PackageFormat = TileExportPackageFormat.Tpkx,
            MaxTiles = 10,
            MaxArtifactBytes = 1024 * 1024,
            RetentionSeconds = 3600,
        };
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task EstimateAsync_WithCompactV2StorageFormatType_ReportsTpkxAndOctetStream()
    {
        var jobService = Substitute.For<ITileExportJobService>();
        var handler = new ImageServerExportTilesHandler(
            _graphProvider,
            _rasterStore,
            NullLogger<ImageServerExportTilesHandler>.Instance,
            _storage,
            jobService);
        var context = CreateContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["storageFormatType"] = ImageServerExportTilesHandler.CompactV2StorageMode,
            ["exportExtent"] = "-180,-85,180,85",
            ["levels"] = "0,1",
            ["format"] = "png",
        };

        var result = await handler.EstimateAsync(context, 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerExportTilesEstimateResponse>>().Which;
        json.Value!.TilePackage.Should().BeTrue();
        json.Value.StorageFormat.Should().Be("tpkx");
        json.Value.ContentType.Should().Be("application/octet-stream");
    }

    private static RasterInfo StoredRaster(long id) => new()
    {
        Id = id,
        LayerId = 1,
        Name = $"raster-{id}",
        Width = 256,
        Height = 256,
        BandCount = 3,
        PixelType = "8BUI",
        Srid = 3857,
        Extent = CogExtent,
        CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private DefaultHttpContext CreateContext(Action<IServiceCollection>? configure = null)
    {
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/exportTiles", services =>
        {
            services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
            services.AddSingleton(_rasterStore);
            services.AddSingleton(_cogStore);
            services.AddSingleton(_tileResolver);
            services.AddSingleton(Options.Create(new LimitsOptions()));
            configure?.Invoke(services);
        });
        context.User = new ClaimsPrincipal(new ClaimsIdentity(authenticationType: "test"));
        return context;
    }

    private static CogRegistration CreateCogRegistration() => new()
    {
        Id = 7,
        LayerId = 1,
        Name = "world cog",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "bucket",
        ObjectKey = "world.tif",
        Metadata = new CogMetadata(256, 256, 3, "uint8", 3857, "DEFLATE", 256, 256, [new(0, 256, 256, 0, [], [])], CogExtent, NoData: "0"),
        CreatedAt = DateTimeOffset.UnixEpoch,
    };
}
