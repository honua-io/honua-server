// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using static Honua.Hosting.UnitTests.Features.SharedCaching.PurgeBackedFixtures;

namespace Honua.Hosting.UnitTests.Features.SharedCaching;

public sealed class TileGenerationTests
{
    private const string GenerationTile = "public, max-age=60, s-maxage=86400, stale-while-revalidate=60, stale-if-error=86400";
    private const string OrdinaryTile = "public, max-age=60, s-maxage=300, stale-while-revalidate=60, stale-if-error=86400";

    private readonly ManualTimeProvider _time = new();

    [UnitTheory]
    [InlineData("tile/{z}/{y}/{x}.pbf", "tile/{z}/{y}/{x}.pbf?g=12-345")]
    [InlineData("https://host/tiles/3/{z}/{x}/{y}.mvt?token=abc", "https://host/tiles/3/{z}/{x}/{y}.mvt?token=abc&g=12-345")]
    public void Address_ManagedLayer_AppendsTheGeneration(string template, string expected)
        => TileGeneration.Address(template, "12-345").Should().Be(expected);

    [UnitTest]
    public void Address_LayerWithoutGeneration_KeepsTheTemplate()
        => TileGeneration.Address("tile/{z}/{y}/{x}.pbf", null).Should().Be("tile/{z}/{y}/{x}.pbf");

    [UnitTheory]
    [InlineData("acme", "3-12")]
    [InlineData("honua", null)]
    public async Task Advertise_CustomManagedSchema_AddressesOnlyTheTableInThatSchema(string bindingSchema, string? expected)
    {
        var changes = Substitute.For<IChangeTracker>();
        changes.GetLayerGenerationAsync(7, Arg.Any<CancellationToken>()).Returns(12L);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(changes).BuildServiceProvider()
        };

        var generation = await TileGeneration.AdvertiseAsync(context, FeaturesTableIn(bindingSchema), CancellationToken.None);

        generation.Should().Be(expected);
    }

    private static TileGenerationTarget FeaturesTableIn(string schema)
    {
        var graph = JsonSerializer.Deserialize($$$"""
            {"revision":3,
             "services":[{"metadata":{"id":"svc","name":"svc"}}],
             "resources":[{"metadata":{"id":"res","name":"res"},"storageBindingIds":["bind"]}],
             "storageBindings":[{"metadata":{"id":"bind"},"resourceId":"res","storageType":"relational-table",
               "locator":"{{{schema}}}.features","storageLayerId":7,
               "options":{"attributesColumn":"attributes","layerDiscriminatorColumn":"layer_id"}}],
             "publications":[{"metadata":{"id":"pub"},"resourceId":"res","serviceId":"svc"}]}
            """, MetadataV2JsonContext.Default.MetadataV2Graph)!;
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch).WithManagedFeatureSchema("acme");
        return new TileGenerationTarget(snapshot, snapshot.Graph.Publications[0], StorageLayerId: 7);
    }

    [UnitTest]
    public async Task Apply_TileAtCurrentGenerationWhilePurgesReachTheCdn_GetsTheGenerationLifetimeAndStaysOutOfProcessCaches()
    {
        var options = Options(layers: []);
        var context = Granted(ResponseCacheClass.Tile, options, await PrimedReliabilityAsync(_time, options));

        SharedCacheResponse.MarkCurrentGeneration(context);
        SharedCacheResponse.Apply(context);
        SharedCacheGuard.Apply(context);

        context.Response.Headers.CacheControl.ToString().Should().Be(GenerationTile);
        SharedCacheResponse.IsPurgeBacked(context).Should().BeTrue();
    }

    [UnitTest]
    public async Task Apply_TileAtCurrentGenerationWithoutCacheTags_KeepsTheOrdinaryLifetime()
    {
        var options = Options(tagHeader: null, layers: []);
        var context = Granted(ResponseCacheClass.Tile, options, await PrimedReliabilityAsync(_time, options));

        SharedCacheResponse.MarkCurrentGeneration(context);
        SharedCacheResponse.Apply(context);

        context.Response.Headers.CacheControl.ToString().Should().Be(OrdinaryTile);
    }

    [UnitTest]
    public async Task Apply_TileAtCurrentGenerationReplayedFromProcessCache_KeepsTheOrdinaryLifetime()
    {
        var options = Options(layers: []);
        var context = Granted(ResponseCacheClass.Tile, options, await PrimedReliabilityAsync(_time, options));

        SharedCacheResponse.MarkCurrentGeneration(context);
        SharedCacheResponse.MarkServedFromProcessCache(context);
        SharedCacheResponse.Apply(context);

        context.Response.Headers.CacheControl.ToString().Should().Be(OrdinaryTile);
    }
}
