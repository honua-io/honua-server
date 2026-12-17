// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.SharedCaching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Hosting.ComponentTests;

[Trait("Tier", "Integration")]
public sealed class OutputCacheStatusTests
{
    [Fact]
    public async Task CachedRoute_FirstAndSecondRead_ReportMissThenHitWithRevision()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var first = await client.GetAsync("/ogc/collections/parcels/tiles/0/0/0");
        using var second = await client.GetAsync("/ogc/collections/parcels/tiles/0/0/0");

        first.Headers.GetValues(OutputCacheStatus.HeaderName).Single()
            .Should().Be("Honua; fwd=miss; detail=\"revision=revision-one\"");
        second.Headers.GetValues(OutputCacheStatus.HeaderName).Single()
            .Should().MatchRegex("^Honua; hit; ttl=(29[0-9]|300); detail=\"revision=revision-one\"$");
    }

    [Fact]
    public async Task CachedRoute_GenerationChangesWithIdenticalContent_ReplacesValidatorAndCacheEntry()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        const string path = "/ogc/collections/parcels/tiles/0/0/0";
        using var first = await client.GetAsync(path);
        using var hit = await client.GetAsync(path);
        hit.Headers.GetValues(OutputCacheStatus.HeaderName).Single().Should().Contain("hit;");
        hit.Headers.ETag.Should().Be(first.Headers.ETag);

        app.Services.GetRequiredService<IConfigurationGenerationSource>()
            .GetGenerationAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(43L));
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        using var changed = await client.SendAsync(request);

        changed.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        changed.Headers.GetValues(OutputCacheStatus.HeaderName).Single().Should().Contain("fwd=miss;");
        changed.Headers.ETag.Should().NotBe(first.Headers.ETag);
        changed.Headers.ETag!.Tag.Should().EndWith("-g43\"");
        (await changed.Content.ReadAsStringAsync()).Should().Be(await first.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CachedRoute_CredentialedRead_ReportsBypass()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/ogc/collections/parcels/tiles/0/0/0");
        request.Headers.Add("X-API-Key", "key");

        using var response = await client.SendAsync(request);

        response.Headers.GetValues(OutputCacheStatus.HeaderName).Single().Should().StartWith("Honua; fwd=bypass");
    }

    [Fact]
    public async Task HitRatio_CdnSharedRoute_NotCountedAndUnsharedRouteCountsMissThenHit()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var monitor = app.Services.GetRequiredService<IPerformanceMonitor>();

        using var sharedFirst = await client.GetAsync("/ogc/collections/parcels/tiles/0/0/0");
        using var sharedSecond = await client.GetAsync("/ogc/collections/parcels/tiles/0/0/0");
        monitor.DidNotReceive().RecordCacheMetrics("output-cache", Arg.Any<string>());

        using var unsharedFirst = await client.GetAsync("/unshared");
        using var unsharedSecond = await client.GetAsync("/unshared");
        Received.InOrder(() =>
        {
            monitor.RecordCacheMetrics("output-cache", "miss");
            monitor.RecordCacheMetrics("output-cache", "hit");
        });
    }

    [Fact]
    public async Task UncachedRoute_HasNoCacheStatus()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/plain");

        response.Headers.Contains(OutputCacheStatus.HeaderName).Should().BeFalse();
    }

    [Fact]
    public async Task CachedRoute_RecordsEntryAgeVariantsHotTilesAndSecurityGuardViolations()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var ages = new ConcurrentBag<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Honua" && instrument.Name == "honua_shared_cache_entry_age_seconds")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => ages.Add(value));
        listener.Start();

        using var first = await client.GetAsync("/ogc/collections/parcels/tiles/0/0/0");
        using var second = await client.GetAsync("/ogc/collections/parcels/tiles/0/0/0");

        ages.Should().NotBeEmpty("serving a cached response must emit honua_shared_cache_entry_age_seconds");
        var tracker = app.Services.GetRequiredService<SharedCacheObservabilityTracker>();
        var snapshot = tracker.GetSnapshot(new SharedCacheRuntimeContext { CdnConfigured = true });
        snapshot.RouteClasses.Should().Contain(item => item.CacheClass == "Tile" && item.Hits >= 1 && item.Misses >= 1);
        snapshot.KeyVariants.Should().Contain(item => item.CacheClass == "Tile" && item.VariantCount >= 1);

        var hotTiles = app.Services.GetRequiredService<HotTileTracker>().GetSnapshot(topLimit: 10);
        hotTiles.TopTiles.Should().Contain(tile => tile.PathAndQuery == "/ogc/collections/parcels/tiles/0/0/0" && tile.HitCount >= 2);

        using var unsafeRequest = new HttpRequestMessage(HttpMethod.Get, "/unsafe-credentialed");
        unsafeRequest.Headers.Add("X-API-Key", "secret");
        using var unsafeResponse = await client.SendAsync(unsafeRequest);
        unsafeResponse.Headers.CacheControl.Should().NotBeNull();
        unsafeResponse.Headers.CacheControl!.Private.Should().BeTrue();
        unsafeResponse.Headers.CacheControl.NoStore.Should().BeTrue();

        var afterSecurity = tracker.GetSnapshot(new SharedCacheRuntimeContext { CdnConfigured = true });
        afterSecurity.SecurityViolations.Should().Contain(v => v.Reason == "credentialed-shared-cacheable");
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        ConfigureOutputCacheServices(builder.Services);
        var app = builder.Build();
        app.UseMiddleware<AuthenticationResponseCacheMiddleware>();
        app.UseOutputCache();
        MapTestRoutes(app);
        await app.StartAsync();
        return app;
    }

    private static void ConfigureOutputCacheServices(IServiceCollection services)
    {
        services.AddETags();
        var generation = Substitute.For<IConfigurationGenerationSource>();
        generation.GetGenerationAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(42L));
        services.AddSingleton(generation);
        services.AddOutputCache(options => options.AddBasePolicy(policy =>
        {
            policy.AddPolicy<RouteTagOutputCachePolicy>();
            policy.AddPolicy<BypassOutputCacheOnCredentialedRequestPolicy>();
            policy.AddPolicy<RequireAnonymousGrantOutputCachePolicy>();
            policy.AddPolicy<CapOutputCacheLifetimeAtCdnLifetimePolicy>();
            policy.AddPolicy<OutputCacheStatusPolicy>();
        }, excludeDefaultPolicy: true));
        var provider = Substitute.For<IMetadataV2GraphProvider>();
        provider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "revision-one", DateTimeOffset.UnixEpoch));
        services.AddSingleton(provider);
        services.AddSingleton(Substitute.For<IPerformanceMonitor>());
        services.AddSingleton(new SharedCacheObservabilityTracker());
        services.AddSingleton(new HotTileTracker());
    }

    private static void MapTestRoutes(WebApplication app)
    {
        app.MapGet("/ogc/collections/{collectionId}/tiles/{z}/{y}/{x}", (HttpContext context) =>
            {
                ResponseAccessVerdict.Record(context, Honua.Core.Features.Security.Domain.AccessDecision.Allowed());
                return Results.Text("tile");
            })
            .WithSharedCacheClass(ResponseCacheClass.Tile)
            .CacheOutput(policy => policy.Expire(TimeSpan.FromHours(1)));
        app.MapGet("/unshared", () => Results.Text("unshared"))
            .CacheOutput(policy => policy.Expire(TimeSpan.FromHours(1)));
        app.MapGet("/plain", () => Results.Text("plain"));
        app.MapGet("/unsafe-credentialed", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "public, s-maxage=300";
            return Results.Text("secret");
        });
    }
}
