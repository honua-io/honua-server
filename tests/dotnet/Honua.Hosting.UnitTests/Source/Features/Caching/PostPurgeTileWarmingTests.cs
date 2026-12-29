// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Hosting.UnitTests.Source.Features.Caching;

public sealed class PostPurgeTileWarmingTests
{
    [UnitTest]
    public void HotTileTracker_RecordAndSelect_OrdersByHitsBoundsCapacityAndMatchesPurgeTargets()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new SharedCacheOptions
        {
            Warming = new SharedCacheWarmingOptions { MaxTrackedTiles = 3, MaxTilesPerWarm = 10 },
        });
        var tracker = new HotTileTracker(options, clock);

        tracker.Record(new HotTileObservation("/tiles/1/5/10/12.mvt", new SharedCacheSubject("parcels", "1"), ["layer:1", "service:parcels"]));
        tracker.Record(new HotTileObservation("/tiles/1/5/10/12.mvt", new SharedCacheSubject("parcels", "1"), ["layer:1", "service:parcels"]));
        tracker.Record(new HotTileObservation("/tiles/2/6/20/21.mvt", new SharedCacheSubject("roads", "2"), ["layer:2", "service:roads"]));
        tracker.Record(new HotTileObservation("/tiles/1/5/10/13.mvt", new SharedCacheSubject("parcels", "1"), ["layer:1", "service:parcels"]));
        // Fourth distinct tile forces eviction of coldest entry while keeping capacity <= 3.
        tracker.Record(new HotTileObservation("/tiles/1/5/10/14.mvt", new SharedCacheSubject("parcels", "1"), ["layer:1", "service:parcels"]));

        tracker.GetSnapshot(topLimit: 10).TrackedCount.Should().Be(3);

        var byPathPrefix = tracker.SelectHotTiles(new HotTileQuery { PurgeTargets = ["/tiles/1/*"] });
        byPathPrefix.Should().NotBeEmpty();
        byPathPrefix[0].PathAndQuery.Should().Be("/tiles/1/5/10/12.mvt");
        byPathPrefix[0].HitCount.Should().Be(2);

        var byTag = tracker.SelectHotTiles(new HotTileQuery { PurgeTargets = [$"{CdnCacheTags.InvalidationPrefix}layer:1"] });
        byTag.Should().NotBeEmpty().And.OnlyContain(tile => tile.LayerId == "1");
    }

    [UnitTest]
    public void HotTileTracker_RecordHttpRequest_IgnoresCredentialedAndWarmLoopRequests()
    {
        var tracker = new HotTileTracker();

        var warmLoopContext = CreateTileContext("/tiles/1/0/0/0.mvt");
        warmLoopContext.Request.Headers[HotTileTracker.WarmRequestHeader] = "1";
        tracker.RecordHttpRequest(warmLoopContext);

        var authenticatedContext = CreateTileContext("/tiles/1/0/0/1.mvt");
        authenticatedContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Bearer"));
        tracker.RecordHttpRequest(authenticatedContext);

        var publicContext = CreateTileContext("/tiles/1/0/0/2.mvt");
        tracker.RecordHttpRequest(publicContext);

        var snapshot = tracker.GetSnapshot(topLimit: 10);
        snapshot.TrackedCount.Should().Be(1);
        snapshot.TopTiles.Single().PathAndQuery.Should().Be("/tiles/1/0/0/2.mvt");
    }

    [UnitTest]
    public void HotTileTracker_RecordHttpRequest_MatchesRegionalExternalEditPurgeTagsForNativeTiles()
    {
        var tracker = new HotTileTracker();
        using var services = new ServiceCollection()
            .Configure<TileOptions>(static options =>
            {
                options.TileExtent = 4096;
                options.TileBuffer = 64;
            })
            .BuildServiceProvider();

        var context = CreateTileContext("/tiles/4/5/10/12.mvt");
        context.RequestServices = services;
        tracker.RecordHttpRequest(context);

        var matches = tracker.SelectHotTiles(new HotTileQuery
        {
            PurgeTargets = ["#honua-region:tiles/4/4/5/6"],
        });

        matches.Select(static tile => tile.PathAndQuery).Should().Equal("/tiles/4/5/10/12.mvt");
    }

    [UnitTest]
    public async Task HttpTileCacheWarmRequester_RequestAsync_SendsAcceptEncodingHeader()
    {
        string[]? capturedEncodings = null;
        using var handler = new CapturingHttpMessageHandler(request =>
        {
            capturedEncodings = request.Headers.AcceptEncoding
                .Select(static header => header.Value)
                .ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(HttpTileCacheWarmRequester.HttpClientName)
            .Returns(_ => new HttpClient(handler, disposeHandler: false));
        var requester = new HttpTileCacheWarmRequester(factory);

        var outcome = await requester.RequestAsync(
            new Uri("https://tiles.example.test/tiles/1/0/0/0.mvt"),
            CancellationToken.None);

        outcome.Should().Be(TileWarmOutcome.Warmed);
        capturedEncodings.Should().NotBeNull();
        capturedEncodings.Should().Contain(["gzip", "deflate", "br"]);

        var services = new ServiceCollection();
        services.AddSharedCachePolicy(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        using var configuredClient = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(HttpTileCacheWarmRequester.HttpClientName);
        configuredClient.DefaultRequestHeaders.AcceptEncoding
            .Select(static header => header.Value)
            .Should().Contain(["gzip", "deflate", "br"]);
    }

    [UnitTest]
    public async Task PostPurgeTileWarmingService_WarmNowAsync_WhenBaseUrlUnset_ReturnsSkipped()
    {
        var tracker = new HotTileTracker();
        tracker.Record(new HotTileObservation("/tiles/1/0/0/0.mvt", new SharedCacheSubject("parcels", "1"), []));
        var requester = new RecordingWarmRequester();
        using var service = new PostPurgeTileWarmingService(tracker, requester);

        var result = await service.WarmNowAsync(new TileWarmRequest(), CancellationToken.None);

        result.Attempted.Should().Be(0);
        result.Skipped.Should().Be(1);
        result.SkippedReason.Should().Contain("WarmBaseUrl");
        requester.RequestedUris.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PostPurgeTileWarmingService_WarmNowAsync_WarmsTopHotTilesAndTracksOutcomes()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var options = CreateWarmingOptions(maxTilesPerWarm: 2, maxConcurrency: 2);
        var tracker = new HotTileTracker(options, clock);
        var subject = new SharedCacheSubject("parcels", "1");
        tracker.Record(new HotTileObservation("/tiles/1/0/0/0.mvt", subject, []));
        tracker.Record(new HotTileObservation("/tiles/1/0/0/0.mvt", subject, []));
        tracker.Record(new HotTileObservation("/tiles/1/0/0/1.mvt", subject, []));
        tracker.Record(new HotTileObservation("/tiles/1/0/0/2.mvt", subject, []));

        var requester = new RecordingWarmRequester(uri =>
            uri.AbsolutePath.EndsWith("/1.mvt", StringComparison.Ordinal) ? TileWarmOutcome.Failed : TileWarmOutcome.Warmed);
        using var service = new PostPurgeTileWarmingService(
            tracker,
            requester,
            new PostPurgeTileWarmingDependencies { Options = options, TimeProvider = clock });

        var result = await service.WarmNowAsync(new TileWarmRequest { Trigger = TileWarmTriggerKind.Admin }, CancellationToken.None);

        result.Trigger.Should().Be("admin");
        result.Attempted.Should().Be(2);
        result.Succeeded.Should().Be(1);
        result.Failed.Should().Be(1);
        requester.RequestedUris.Select(static u => u.AbsolutePath).Should().Contain("/tiles/1/0/0/0.mvt");

        var status = service.GetStatus();
        status.TotalRuns.Should().Be(1);
        status.TotalWarmed.Should().Be(1);
        status.TotalFailed.Should().Be(1);
        status.LastRun.Should().NotBeNull();
    }

    [UnitTest]
    public async Task PostPurgeTileWarmingService_WarmNowAsync_WhenCancelledMidBatch_DrainsInFlightBeforeDispose()
    {
        var options = CreateWarmingOptions(maxTilesPerWarm: 10, maxConcurrency: 1);
        var tracker = new HotTileTracker(options);
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requesterCompleted = false;

        var requester = new AsyncWarmRequester(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            requesterCompleted = true;
            return TileWarmOutcome.Warmed;
        });
        using var service = new PostPurgeTileWarmingService(
            tracker,
            requester,
            new PostPurgeTileWarmingDependencies { Options = options });

        var runTask = service.WarmNowAsync(
            new TileWarmRequest { ExplicitPaths = ["/tiles/1/0/0/0.mvt", "/tiles/1/0/0/1.mvt"] },
            cts.Token);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();

        var completedBeforeRelease = await Task.WhenAny(runTask, Task.Delay(50));
        completedBeforeRelease.Should().NotBeSameAs(runTask);
        runTask.IsCompleted.Should().BeFalse();

        release.TrySetResult();

        Func<Task> act = async () => await runTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
        requesterCompleted.Should().BeTrue();
    }

    private static StaticOptionsMonitor CreateWarmingOptions(int maxTilesPerWarm, int maxConcurrency)
        => new(new SharedCacheOptions
        {
            Warming = new SharedCacheWarmingOptions
            {
                Enabled = true,
                WarmBaseUrl = "https://tiles.example.test",
                MaxTilesPerWarm = maxTilesPerWarm,
                MaxRequestsPerSecond = 500,
                MaxConcurrency = maxConcurrency,
            },
        });

    [UnitTest]
    public async Task PostPurgeTileWarmingService_NotifyPurgeSubmitted_WarmsMatchingTilesAndHonorsCooldown()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var options = new StaticOptionsMonitor(new SharedCacheOptions
        {
            Warming = new SharedCacheWarmingOptions
            {
                Enabled = true,
                WarmBaseUrl = "https://tiles.example.test",
                MaxRequestsPerSecond = 500,
                CooldownSeconds = 60,
            },
        });
        var tracker = new HotTileTracker(options, clock);
        tracker.Record(new HotTileObservation("/tiles/4/2/1/1.mvt", new SharedCacheSubject("parcels", "4"), ["layer:4"]));
        tracker.Record(new HotTileObservation("/tiles/9/2/1/1.mvt", new SharedCacheSubject("other", "9"), ["layer:9"]));

        using var warmSignals = new SemaphoreSlim(0);
        var requester = new RecordingWarmRequester(_ =>
        {
            warmSignals.Release();
            return TileWarmOutcome.Warmed;
        });
        using var service = new PostPurgeTileWarmingService(
            tracker,
            requester,
            new PostPurgeTileWarmingDependencies { Options = options, TimeProvider = clock });

        service.NotifyPurgeSubmitted([$"{CdnCacheTags.InvalidationPrefix}layer:4"]);
        (await warmSignals.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        await WaitForCompletedRunsAsync(service, expectedRuns: 1);

        requester.RequestedUris.Select(static uri => uri.AbsolutePath).Should().Equal("/tiles/4/2/1/1.mvt");

        // Second purge inside the cooldown window must not dispatch a duplicate warm run.
        service.NotifyPurgeSubmitted([$"{CdnCacheTags.InvalidationPrefix}layer:4"]);
        await Task.Delay(50);

        service.GetStatus().TotalRuns.Should().Be(1);
        requester.RequestedUris.Select(static uri => uri.AbsolutePath).Should().Equal("/tiles/4/2/1/1.mvt");

        clock.Advance(TimeSpan.FromSeconds(61));
        service.NotifyPurgeSubmitted([$"{CdnCacheTags.InvalidationPrefix}layer:4"]);
        (await warmSignals.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        await WaitForCompletedRunsAsync(service, expectedRuns: 2);

        service.GetStatus().TotalRuns.Should().Be(2);
        requester.RequestedUris.Select(static uri => uri.AbsolutePath)
            .Should().Equal("/tiles/4/2/1/1.mvt", "/tiles/4/2/1/1.mvt");
    }

    private static async Task WaitForCompletedRunsAsync(PostPurgeTileWarmingService service, long expectedRuns)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var status = service.GetStatus();
            if (status.TotalRuns >= expectedRuns && !status.IsRunning)
            {
                return;
            }

            await Task.Delay(10);
        }

        service.GetStatus().TotalRuns.Should().BeGreaterThanOrEqualTo(expectedRuns);
        service.GetStatus().IsRunning.Should().BeFalse();
    }

    private static DefaultHttpContext CreateTileContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Response.StatusCode = StatusCodes.Status200OK;
        SharedCacheResponse.UseClass(context, ResponseCacheClass.Tile);
        return context;
    }

    private sealed class AsyncWarmRequester(Func<Uri, CancellationToken, Task<TileWarmOutcome>> handler)
        : ITileCacheWarmRequester
    {
        public Task<TileWarmOutcome> RequestAsync(Uri targetUri, CancellationToken cancellationToken)
            => handler(targetUri, cancellationToken);
    }

    private sealed class RecordingWarmRequester(Func<Uri, TileWarmOutcome>? handler = null) : ITileCacheWarmRequester
    {
        public ConcurrentBag<Uri> RequestedUris { get; } = [];

        public Task<TileWarmOutcome> RequestAsync(Uri targetUri, CancellationToken cancellationToken)
        {
            RequestedUris.Add(targetUri);
            return Task.FromResult(handler?.Invoke(targetUri) ?? TileWarmOutcome.Warmed);
        }
    }

    private sealed class StaticOptionsMonitor(SharedCacheOptions currentValue) : IOptionsMonitor<SharedCacheOptions>
    {
        public SharedCacheOptions CurrentValue { get; } = currentValue;
        public SharedCacheOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SharedCacheOptions, string?> listener) => null;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class CapturingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
