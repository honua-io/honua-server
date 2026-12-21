// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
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
    private readonly ConcurrentQueue<string> _warnings = new();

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
        _warnings.Should().HaveCount(2);
        _warnings.Should().Contain(message => message.Contains("41", StringComparison.Ordinal));
        _warnings.Should().Contain(message => message.Contains("42", StringComparison.Ordinal));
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
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(new CapturingLoggerProvider(_warnings)))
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

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> warnings) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(warnings);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
