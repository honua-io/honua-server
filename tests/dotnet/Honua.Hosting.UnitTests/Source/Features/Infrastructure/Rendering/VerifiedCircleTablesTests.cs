// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class VerifiedCircleTablesTests
{
    private static readonly SKPoint[] Points = [new(20, 20), new(40, 40)];

    [UnitTest]
    public void TryDraw_VerificationThrows_LeavesEveryMapToSkiaAndWarnsOnce()
    {
        var logger = new RecordingLogger();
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
        logger.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, int Id, Exception? Exception)>(
            entry => entry.Level == LogLevel.Warning && entry.Id == 3478 && entry.Exception is InvalidOperationException);
    }

    [UnitTest]
    public void TryDraw_PixelsDiffer_LeavesEveryMapToSkiaAndWarnsOnce()
    {
        var logger = new RecordingLogger();
        var tables = new VerifiedCircleTables(static _ => false) { Logger = logger };

        AssertLeftToSkia(tables);
        AssertLeftToSkia(tables);

        logger.Entries.Should().Equal((LogLevel.Warning, 3477, null));
    }

    [UnitTest]
    public void ForRadius_OneRadiusFails_KeepsTheOthers()
    {
        var logger = new RecordingLogger();
        var tables = new VerifiedCircleTables(static table => table.Radius != 2) { Logger = logger };

        Enumerable.Range(1, 4).Select(radius => tables.ForRadius(radius)?.Radius).Should().Equal(1, null, 3, 4);
        logger.Entries.Should().ContainSingle();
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
    public async Task CircleTableLogging_Start_GivesSharedTablesTheHostLogger()
    {
        var previous = VerifiedCircleTables.Shared.Logger;
        using var factory = LoggerFactory.Create(static _ => { });
        var logger = factory.CreateLogger<VerifiedCircleTables>();
        try
        {
            await new CircleTableLogging(logger).StartAsync(CancellationToken.None);

            VerifiedCircleTables.Shared.Logger.Should().BeSameAs(logger);
        }
        finally
        {
            VerifiedCircleTables.Shared.Logger = previous;
        }
    }

    private static void AssertLeftToSkia(VerifiedCircleTables tables)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = SKColors.Black };

        OpaqueCirclePainter.TryDraw(surface.Canvas, Points, (tables, style)).Should().BeNull();
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<(LogLevel Level, int Id, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, eventId.Id, exception));
    }
}
