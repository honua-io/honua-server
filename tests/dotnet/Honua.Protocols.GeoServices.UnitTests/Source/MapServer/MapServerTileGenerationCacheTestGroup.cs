// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Caching;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

// MapServerEndpoints caches tile generations in a process-wide static dictionary.
// Tests that reset or observe that cache must not run in parallel.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MapServerTileGenerationCacheTestGroup
{
    public const string Name = "MapServer tile generation cache";
}

[Collection(MapServerTileGenerationCacheTestGroup.Name)]
[Protocol(TestProtocols.MapServer)]
public sealed class CloudTileGenerationCacheTelemetryTests
{
    private const int GenerationReadFailedEventId = 1151;
    private readonly TestTimeProvider _clock = new();
    private readonly ILogger _logger = CreateEnabledLogger();
    private string _scopeKey = string.Empty;

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task ResolveAsync_WhenChangeTrackerThrows_RecordsExceptionOnActivityAndLogsWarning()
    {
        CloudTileGenerationCache.ResetForTests();
        _scopeKey = CloudTileCache.FormatScopeKey("tenant-a", "public");

        var initial = await ResolveAsync(CreateTracker(42L));
        initial.Should().Be(42L);

        _clock.Now = _clock.Now.AddSeconds(3);
        using var listener = CreateActivityListener();
        using var activity = HonuaTelemetry.StartActivity("tile.generation.test");
        activity.Should().NotBeNull();

        var held = await ResolveAsync(CreateFailingTracker());

        held.Should().Be(42L);
        activity!.Status.Should().Be(ActivityStatusCode.Error);
        activity.Events.Should().Contain(e =>
            e.Name == "exception" &&
            e.Tags.Any(t => t.Key == "exception.type" && t.Value != null && string.Equals(t.Value.ToString(), typeof(InvalidOperationException).FullName, StringComparison.Ordinal)));

        var warningCall = Assert.Single(GetWarningLogCalls());
        var args = warningCall.GetArguments();
        ((EventId)args[1]!).Id.Should().Be(GenerationReadFailedEventId);
        args[2]!.ToString().Should().Contain("42");
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task ResolveAsync_ConcurrentFailuresInOneWindow_LogsOneWarningPerWindow()
    {
        CloudTileGenerationCache.ResetForTests();
        _scopeKey = CloudTileCache.FormatScopeKey("tenant-b", "public");
        (await ResolveAsync(CreateTracker(7L))).Should().Be(7L);

        _clock.Now = _clock.Now.AddSeconds(3);
        var pendingRead = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledTracker = Substitute.For<IChangeTracker>();
        stalledTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(pendingRead.Task);
        var concurrentReads = new[] { ResolveAsync(stalledTracker), ResolveAsync(stalledTracker) };
        pendingRead.SetException(new InvalidOperationException("change tracker unreachable"));

        (await Task.WhenAll(concurrentReads)).Should().Equal(7L, 7L);
        await stalledTracker.Received(2).GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
        GetWarningLogCalls().Should().HaveCount(1);

        _clock.Now = _clock.Now.AddSeconds(2);
        (await ResolveAsync(CreateFailingTracker())).Should().Be(7L);
        GetWarningLogCalls().Should().HaveCount(2);
    }

    private Task<long> ResolveAsync(IChangeTracker tracker)
        => CloudTileGenerationCache.ResolveAsync(
            new TileGenerationRequest(Substitute.For<ICloudFileStorage>(), new CloudStorageOptions { Enabled = true }, tracker)
            {
                TimeProvider = _clock,
                ScopeKey = _scopeKey,
                Logger = _logger
            },
            CancellationToken.None);

    private NSubstitute.Core.ICall[] GetWarningLogCalls()
        => _logger.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Where(static call => call.GetArguments()[0] is LogLevel.Warning)
            .ToArray();

    private static ILogger CreateEnabledLogger()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static IChangeTracker CreateTracker(long generation)
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(generation);
        return tracker;
    }

    private static IChangeTracker CreateFailingTracker()
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("change tracker unreachable"));
        return tracker;
    }

    private static ActivityListener CreateActivityListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == HonuaTelemetry.ServiceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
