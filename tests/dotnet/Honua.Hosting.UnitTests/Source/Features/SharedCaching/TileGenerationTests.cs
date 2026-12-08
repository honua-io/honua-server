// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;

namespace Honua.Hosting.UnitTests.Features.SharedCaching;

public sealed class TileGenerationTests
{
    [UnitTheory]
    [InlineData("tile/{z}/{y}/{x}.pbf", "tile/{z}/{y}/{x}.pbf?g=12-345")]
    [InlineData("https://host/tiles/3/{z}/{x}/{y}.mvt?token=abc", "https://host/tiles/3/{z}/{x}/{y}.mvt?token=abc&g=12-345")]
    public void Address_ManagedLayer_AppendsTheGeneration(string template, string expected)
        => TileGeneration.Address(template, "12-345").Should().Be(expected);

    [UnitTest]
    public void Address_LayerWithoutGeneration_KeepsTheTemplate()
        => TileGeneration.Address("tile/{z}/{y}/{x}.pbf", null).Should().Be("tile/{z}/{y}/{x}.pbf");

    [UnitTest]
    public void Apply_TileAtCurrentGeneration_GivesTheCdnTheGenerationLifetime()
    {
        var context = SharedCacheTestContexts.GrantedTile();

        SharedCacheResponse.UseLifetime(context, new SharedCacheOptions().GenerationTile);
        SharedCacheResponse.Apply(context);
        SharedCacheGuard.Apply(context);

        context.Response.Headers.CacheControl.ToString()
            .Should().Be("public, max-age=60, s-maxage=86400, stale-while-revalidate=60, stale-if-error=86400");
    }
}
