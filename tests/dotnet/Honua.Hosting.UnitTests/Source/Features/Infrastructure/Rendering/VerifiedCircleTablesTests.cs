// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class VerifiedCircleTablesTests
{
    private static readonly SKPoint[] Points = [new(20, 20), new(40, 40)];

    [UnitTest]
    public void TryDraw_VerificationThrows_LeavesEveryMapToSkiaAndWarnsOnce()
    {
        var logger = CreateLogger();
        var attempts = 0;
        var tables = new VerifiedCircleTables(_ =>
        {
            attempts++;
            throw new InvalidOperationException("no surface");
        })
        {
            Logger = logger
        };

        AssertLeftToSkia(tables);
        AssertLeftToSkia(tables);

        attempts.Should().Be(1);
        Entries(logger).Should().Equal((LogLevel.Warning, 3478, typeof(InvalidOperationException)));
    }

    [UnitTest]
    public void TryDraw_PixelsDiffer_LeavesEveryMapToSkiaAndWarnsOnce()
    {
        var logger = CreateLogger();
        var tables = new VerifiedCircleTables(static _ => false) { Logger = logger };

        AssertLeftToSkia(tables);
        AssertLeftToSkia(tables);

        Entries(logger).Should().Equal((LogLevel.Warning, 3477, null));
    }

    [UnitTest]
    public void ForRadius_OneRadiusFails_KeepsTheOthers()
    {
        var logger = CreateLogger();
        var tables = new VerifiedCircleTables(static table => table.Radius != 2) { Logger = logger };

        Enumerable.Range(1, 4).Select(radius => tables.ForRadius(radius)?.Radius).Should().Equal(1, null, 3, 4);
        Entries(logger).Should().ContainSingle();
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void MatchesSkia_InstalledLibrary_AcceptsTable(int radius)
    {
        OpaqueCirclePainter.MatchesSkia(new CircleCoverageTable(radius)).Should().BeTrue();
    }

    [UnitTest]
    public async Task CircleTableLogging_UntilDisposed_GivesSharedTablesTheHostLogger()
    {
        using var factory = LoggerFactory.Create(static _ => { });
        var logger = factory.CreateLogger<VerifiedCircleTables>();
        using (var host = new CircleTableLogging(logger))
        {
            await host.StartAsync(CancellationToken.None);
            await host.StopAsync(CancellationToken.None);

            VerifiedCircleTables.Shared.Logger.Should().BeSameAs(logger);
        }

        VerifiedCircleTables.Shared.Logger.Should().BeSameAs(NullLogger.Instance);
    }

    [UnitTest]
    public async Task CircleTableLogging_DisposedAfterAnotherHostStarts_KeepsTheNewerLogger()
    {
        using var factory = LoggerFactory.Create(static _ => { });
        var newer = factory.CreateLogger<VerifiedCircleTables>();
        using var newerHost = new CircleTableLogging(newer);
        using (var olderHost = new CircleTableLogging(new Logger<VerifiedCircleTables>(factory)))
        {
            await olderHost.StartAsync(CancellationToken.None);
            await newerHost.StartAsync(CancellationToken.None);
        }

        VerifiedCircleTables.Shared.Logger.Should().BeSameAs(newer);
    }

    private static void AssertLeftToSkia(VerifiedCircleTables tables)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = SKColors.Black };

        OpaqueCirclePainter.TryDraw(surface.Canvas, Points, (tables, style)).Should().BeNull();
    }

    private static ILogger CreateLogger()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static IEnumerable<(LogLevel Level, int Id, Type? Exception)> Entries(ILogger logger) =>
        from call in logger.ReceivedCalls()
        where call.GetMethodInfo().Name == nameof(ILogger.Log)
        let arguments = call.GetArguments()
        select ((LogLevel)arguments[0]!, ((EventId)arguments[1]!).Id, arguments[3]?.GetType());
}
