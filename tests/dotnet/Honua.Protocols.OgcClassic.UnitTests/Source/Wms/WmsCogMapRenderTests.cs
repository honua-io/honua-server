// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13)]
public sealed class WmsCogMapRenderTests
{
    // 512 x 512 at 38.2185 m with 256-pixel tiles: its overview is the single zoom-11 tile 327/791.
    private static readonly RasterExtent CogExtent = new()
    {
        XMin = -13638811.83098057,
        YMin = 4539747.983913188,
        XMax = -13619243.951739565,
        YMax = 4559315.863154193,
    };

    private readonly ICogTileResolver _resolver = Substitute.For<ICogTileResolver>();
    private readonly ILogger _logger = Substitute.For<ILogger>();

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_MoreTileReadsThanTheLimit_ReturnsServiceExceptionWithoutReading()
    {
        var registrations = Enumerable.Range(1, 65).Select(id => Registration(id)).ToArray();
        var context = CreateContext();

        var result = await RenderAsync(context, registrations);

        result.ImageBytes.Should().BeNull();
        result.ErrorResult.Should().NotBeNull("a mosaic too large to compose must not answer with a blank image");
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("COG tile reads");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var code).Should().BeTrue();
        code.Should().Be(StatusCodes.Status413PayloadTooLarge);
        await _resolver.DidNotReceiveWithAnyArgs().GetTileAsync(default!, default, default, default, default, default);
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_EveryTileReadFails_ReturnsUncachedServiceExceptionAndLogsEachRegistration()
    {
        _resolver.GetTileAsync(Arg.Any<CogRegistration>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<RasterFormat>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("storage unreachable"));
        var context = CreateContext();

        var result = await RenderAsync(context, [Registration(41), Registration(42)]);

        result.ImageBytes.Should().BeNull();
        result.ErrorResult.Should().NotBeNull("unreadable imagery must not answer with a blank image");
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("could not be read");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var code)
            .Should().BeTrue("a storage outage must not be replayed from the cache");
        code.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var warnings = LoggedWarnings();
        warnings.Should().HaveCount(2);
        warnings.Should().Contain(message => message.Contains("41", StringComparison.Ordinal));
        warnings.Should().Contain(message => message.Contains("42", StringComparison.Ordinal));
    }

    // protects=WMS draws every registered COG of a layer; fails_when=a COG off the tile grid or in another projection is
    // left out of the map or read as stored samples; no_claim=accuracy of the reprojected tiles.
    [UnitTheory]
    [InlineData(3857)]
    [InlineData(4326)]
    public async Task RenderFromRegisteredCogsAsync_CogThatNeedsReprojection_DrawsItsTiles(int srid)
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(new RasterResult { Data = SolidPng(SKColors.Red), ContentType = "image/png", Width = 256, Height = 256 });

        var result = await RenderAsync(CreateContext(), [ReprojectedRegistration(srid)]);

        using var map = SKBitmap.Decode(result.ImageBytes);
        map.GetPixel(32, 32).Should().Be(SKColors.Red);
        await _resolver.Received().GetTileAsync(
            Arg.Any<CogRegistration>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), RasterFormat.PNG, Arg.Any<CancellationToken>());
    }

    // protects=a map says why imagery is missing; fails_when=a refused tile leaves a hole in a successful map;
    // no_claim=tiles outside the COG, which are simply empty.
    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_RefusedTile_ReturnsTheRefusal()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default).ThrowsAsyncForAnyArgs(new CogTileRefusedException(
            new CogTileLookup(null, false) { Failure = new CogTileFailure(CogTileFailureReason.BudgetExceeded, "Build overviews.") }));
        var context = CreateContext();

        var result = await RenderAsync(context, [ReprojectedRegistration(3857)]);

        result.ImageBytes.Should().BeNull();
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("Build overviews.");
    }

    // protects=layers with many scenes still draw; fails_when=more scenes than the read limit answer with an error;
    // no_claim=which scene is on top where they overlap.
    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_MoreReprojectedScenesThanTheReadLimit_DrawsTheLayerTiles()
    {
        _resolver.GetTileForLayerAsync(default!, default).ReturnsForAnyArgs(new CogTileLookup(
            new RasterResult { Data = SolidPng(SKColors.Red), ContentType = "image/png", Width = 256, Height = 256 }, false));

        var result = await RenderAsync(CreateContext(), [.. Enumerable.Repeat(ReprojectedRegistration(4326), 65)]);

        using var map = SKBitmap.Decode(result.ImageBytes);
        map.GetPixel(32, 32).Should().Be(SKColors.Red);
    }

    // protects=one undrawable file does not hide its neighbours; fails_when=the map fails although another file has
    // imagery; no_claim=refusals that would leave holes, which fail the map.
    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_OneUnsupportedFile_DrawsTheOthers()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(call =>
            call.Arg<CogRegistration>().Id == 8
                ? throw new CogTileRefusedException(new CogTileLookup(null, false) { Failure = new CogTileFailure(CogTileFailureReason.UnsupportedSampleType, "No.") })
                : new RasterResult { Data = SolidPng(SKColors.Red), ContentType = "image/png", Width = 256, Height = 256 });

        var result = await RenderAsync(CreateContext(), [ReprojectedRegistration(4326) with { Id = 8 }, ReprojectedRegistration(4326)]);

        using var map = SKBitmap.Decode(result.ImageBytes);
        map.GetPixel(32, 32).Should().Be(SKColors.Red);
    }

    // protects=an unsupported file never hides that other imagery was refused; fails_when=the map succeeds with a hole;
    // no_claim=files that are only unsupported.
    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_UnsupportedFileBeforeRefusedTile_ReturnsTheRefusal()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(call =>
            call.Arg<CogRegistration>().Id switch
            {
                8 => throw new CogTileRefusedException(new CogTileLookup(null, false) { Failure = new CogTileFailure(CogTileFailureReason.UnsupportedSampleType, "No.") }),
                9 => throw new CogTileRefusedException(new CogTileLookup(null, false) { Failure = new CogTileFailure(CogTileFailureReason.BudgetExceeded, "Build overviews.") }),
                _ => new RasterResult { Data = SolidPng(SKColors.Red), ContentType = "image/png", Width = 256, Height = 256 },
            });
        var context = CreateContext();
        var scene = ReprojectedRegistration(4326);

        var result = await RenderAsync(context, [scene with { Id = 8 }, scene with { Id = 9 }, scene]);

        result.ImageBytes.Should().BeNull();
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("Build overviews.");
    }

    // protects=the newest file is on top whatever projection it is stored in, and a tile that is not stored as such is still
    // drawn; fails_when=files on the tile grid cover newer ones or their missing raw samples leave the map blank;
    // no_claim=blending where a file is transparent.
    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenderFromRegisteredCogsAsync_StoredAndReprojectedFiles_DrawsTheFirstOnTop(bool reprojectedFirst)
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(call =>
            call.Arg<RasterFormat>() == RasterFormat.Raw
                ? null
                : new RasterResult
                {
                    Data = SolidPng(call.Arg<CogRegistration>().Id == 7 ? SKColors.Red : SKColors.Blue),
                    ContentType = "image/png",
                    Width = 256,
                    Height = 256,
                });
        CogRegistration[] files = [ReprojectedRegistration(4326), Registration(1)];

        var result = await RenderAsync(CreateContext(), reprojectedFirst ? files : [files[1], files[0]]);

        using var map = SKBitmap.Decode(result.ImageBytes);
        map.GetPixel(32, 32).Should().Be(reprojectedFirst ? SKColors.Red : SKColors.Blue);
    }

    // protects=a storage outage is reported; fails_when=empty tiles beyond the edge of a file make the map look blank but
    // successful; no_claim=maps where some imagery could be read.
    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_ReadsFailBesideEmptyTiles_ReturnsServiceUnavailable()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(call =>
            call.Arg<CogRegistration>().Id == 8 ? throw new IOException("storage unreachable") : (RasterResult?)null);
        var context = CreateContext();

        var result = await RenderAsync(context, [ReprojectedRegistration(4326) with { Id = 8 }, ReprojectedRegistration(4326)]);

        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("could not be read");
    }

    // protects=damaged imagery is reported; fails_when=a file whose tiles cannot be read makes a successful blank map;
    // no_claim=maps where some imagery could be read.
    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_UnreadableTiles_ReturnsServiceUnavailable()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new CogTileRefusedException(new CogTileLookup(null, false) { ReadFailed = true }));
        var context = CreateContext();

        var result = await RenderAsync(context, [Registration(1)]);

        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("could not be read");
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_OnlyWebMercatorFileIsUnsupported_ReturnsServiceException()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new CogTileRefusedException(new CogTileLookup(null, false)
            {
                Failure = new CogTileFailure(CogTileFailureReason.UnsupportedSampleType, "Unsupported sample type."),
            }));
        var context = CreateContext();

        var result = await RenderAsync(context, [Registration(1)]);

        result.ImageBytes.Should().BeNull();
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("Unsupported sample type.");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var code).Should().BeTrue();
        code.Should().Be(StatusCodes.Status415UnsupportedMediaType);
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_FallbackStorageOutage_ReturnsUncachedServiceUnavailable()
    {
        _resolver.GetTileForLayerAsync(default!, default)
            .ReturnsForAnyArgs(new CogTileLookup(null, false) { ReadFailed = true });
        var context = CreateContext();

        var result = await RenderAsync(context, [.. Enumerable.Repeat(ReprojectedRegistration(4326), 65)]);

        result.ImageBytes.Should().BeNull();
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("could not be read");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var code).Should().BeTrue();
        code.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_FallbackFirstCogFailsSecondAnswers_DrawsTile()
    {
        _resolver.GetTileForLayerAsync(default!, default)
            .ReturnsForAnyArgs(new CogTileLookup(
                new RasterResult { Data = SolidPng(SKColors.Red), ContentType = "image/png", Width = 256, Height = 256 },
                false)
            {
                ReadFailed = true,
            });

        var result = await RenderAsync(CreateContext(), [.. Enumerable.Repeat(ReprojectedRegistration(4326), 65)]);

        result.ErrorResult.Should().BeNull();
        using var map = SKBitmap.Decode(result.ImageBytes);
        map.GetPixel(32, 32).Should().Be(SKColors.Red);
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_AllEncodedTilesUndecodable_ReturnsUncachedServiceUnavailableAndLogsTileAddress()
    {
        var requested = (Zoom: -1, Row: -1, Col: -1);
        _resolver.GetTileAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                requested = (call.ArgAt<int>(1), call.ArgAt<int>(2), call.ArgAt<int>(3));
                return new RasterResult { Data = [0x00, 0x01, 0x02, 0x03], ContentType = "image/png", Width = 256, Height = 256 };
            });
        var context = CreateContext();

        var result = await RenderAsync(context, [ReprojectedRegistration(4326) with { Id = 41 }]);

        result.ImageBytes.Should().BeNull();
        result.ErrorResult.Should().NotBeNull("undecodable imagery must not answer with a blank 200 PNG");
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("could not be read");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var code)
            .Should().BeTrue("an undecodable map must not be replayed from the cache");
        code.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var warnings = LoggedWarnings();
        warnings.Should().ContainSingle();
        warnings[0].Should().Contain("41");
        warnings[0].Should().Contain($"z{requested.Zoom}");
        warnings[0].Should().Contain($"row {requested.Row}");
        warnings[0].Should().Contain($"col {requested.Col}");
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_AllRawSampleTilesUndecodable_ReturnsUncachedServiceUnavailableAndLogsTileAddress()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(new RasterResult { Data = [0x01, 0x02, 0x03], ContentType = "application/octet-stream", Width = 256, Height = 256 });
        var context = CreateContext();

        var result = await RenderAsync(context, [Registration(41)]);

        result.ImageBytes.Should().BeNull();
        result.ErrorResult.Should().NotBeNull("undecodable raw sample tiles must not answer with a blank 200 PNG");
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("could not be read");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var code).Should().BeTrue();
        code.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var warnings = LoggedWarnings();
        warnings.Should().ContainSingle();
        warnings[0].Should().Contain("41");
        warnings[0].Should().Contain("z11");
        warnings[0].Should().Contain("row 791");
        warnings[0].Should().Contain("col 327");
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_OneTileUndecodableBesideValidTile_LogsFailureAndDrawsValidTile()
    {
        _resolver.GetTileAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(call => call.Arg<CogRegistration>().Id == 41
                ? new RasterResult { Data = [0x01, 0x02, 0x03], ContentType = "application/octet-stream", Width = 256, Height = 256 }
                : new RasterResult { Data = SolidPng(SKColors.Red), ContentType = "image/png", Width = 256, Height = 256 });
        var context = CreateContext();

        var result = await RenderAsync(context, [Registration(41), ReprojectedRegistration(4326) with { Id = 42 }]);

        result.ErrorResult.Should().BeNull();
        using var map = SKBitmap.Decode(result.ImageBytes);
        map.GetPixel(32, 32).Should().Be(SKColors.Red);
        var warnings = LoggedWarnings();
        warnings.Should().ContainSingle();
        warnings[0].Should().Contain("41");
        warnings[0].Should().Contain("z11");
        warnings[0].Should().Contain("row 791");
        warnings[0].Should().Contain("col 327");
    }

    [UnitTest]
    public async Task RenderFromRegisteredCogsAsync_FallbackAllTilesUndecodable_ReturnsUncachedServiceUnavailableAndLogsLayerAddress()
    {
        var requested = (Zoom: -1, Row: -1, Col: -1);
        _resolver.GetTileForLayerAsync(default!, default)
            .ReturnsForAnyArgs(call =>
            {
                var request = call.Arg<CogLayerTileRequest>();
                requested = (request.Level, request.Row, request.Col);
                return new CogTileLookup(
                    new RasterResult { Data = [0x00, 0x01, 0x02, 0x03], ContentType = "image/png", Width = 256, Height = 256 },
                    false);
            });
        var context = CreateContext();

        var result = await RenderAsync(context, [.. Enumerable.Repeat(ReprojectedRegistration(4326), 65)]);

        result.ImageBytes.Should().BeNull();
        result.ErrorResult.Should().NotBeNull("undecodable fallback tiles must not answer with a blank 200 PNG");
        (await ExecuteServiceExceptionAsync(context, result)).Should().Contain("could not be read");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var code).Should().BeTrue();
        code.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var warnings = LoggedWarnings();
        warnings.Should().NotBeEmpty();
        warnings.Should().Contain(message =>
            message.Contains("layer 1", StringComparison.Ordinal)
            && message.Contains($"z{requested.Zoom}", StringComparison.Ordinal)
            && message.Contains($"row {requested.Row}", StringComparison.Ordinal)
            && message.Contains($"col {requested.Col}", StringComparison.Ordinal));
    }

    // 700 x 700 pixels do not divide the tile grid, whatever the projection.
    private static CogRegistration ReprojectedRegistration(int srid)
    {
        var template = Registration(7);
        return template with
        {
            Metadata = template.Metadata! with
            {
                Width = 700,
                Height = 700,
                Srid = srid,
                OverviewLevels = [Overview(700)],
                Extent = srid == 3857
                    ? CogExtent
                    : new RasterExtent { XMin = -122.6, YMin = 37.6, XMax = -122.2, YMax = 38.0, Srid = 4326 },
            },
        };
    }

    private static byte[] SolidPng(SKColor color)
    {
        using var bitmap = new SKBitmap(256, 256);
        bitmap.Erase(color);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static async Task<string> ExecuteServiceExceptionAsync(
        HttpContext context,
        OgcClassicRasterSupport.RasterMapRenderResult result)
    {
        await result.ErrorResult!.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var body = await reader.ReadToEndAsync();
        body.Should().Contain("ServiceExceptionReport");
        return body;
    }

    private async Task<OgcClassicRasterSupport.RasterMapRenderResult> RenderAsync(
        HttpContext context,
        CogRegistration[] registrations)
    {
        var extent = new OgcClassicRasterSupport.CogMercatorExtent
        {
            XMin = CogExtent.XMin,
            YMin = CogExtent.YMin,
            XMax = CogExtent.XMax,
            YMax = CogExtent.YMax,
        };
        var input = new OgcClassicRasterSupport.RasterMapRenderInput
        {
            StorageLayerId = 1,
            Extent = new SkiaMapRenderer.RenderExtent(CogExtent.XMin, CogExtent.YMin, CogExtent.XMax, CogExtent.YMax),
            RequestSrid = 3857,
            Width = 64,
            Height = 64,
        };
        return await OgcClassicRasterSupport.RenderFromRegisteredCogsAsync(
            context, (_resolver, registrations, extent, input), CancellationToken.None);
    }

    private DefaultHttpContext CreateContext()
    {
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var loggerProvider = Substitute.For<ILoggerProvider>();
        loggerProvider.CreateLogger(Arg.Any<string>()).Returns(_logger);
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(loggerProvider))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/rest/services/test/MapServer/WMS";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static CogRegistration Registration(long id) => new()
    {
        Id = id,
        LayerId = 1,
        Name = $"mosaic part {id}",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "fixtures",
        ObjectKey = $"cog/part-{id}.tif",
        Metadata = new CogMetadata(
            512, 512, 3, "uint8", 3857, "DEFLATE", 256, 256,
            [Overview(512), Overview(256)], CogExtent, PhotometricInterpretation: 2),
        CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static CogOverviewLevel Overview(int width) => new(0, width, width, 0, [], []);

    private string[] LoggedWarnings() => _logger.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
        .Select(call => call.GetArguments())
        .Where(arguments => arguments[0] is LogLevel.Warning)
        .Select(arguments => arguments[2]?.ToString() ?? string.Empty)
        .ToArray();
}
