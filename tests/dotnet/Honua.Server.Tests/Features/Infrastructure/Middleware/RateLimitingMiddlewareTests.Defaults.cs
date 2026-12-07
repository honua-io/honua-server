// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.RateLimiting;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

public sealed partial class RateLimitingMiddlewareTests
{
    private const int DesktopPagingQueriesPerMinute = 600;

    [UnitTest]
    public async Task ShippedSettings_DesktopGisPagingOneLayer_IsNeverRefused()
    {
        using var provider = new ServiceCollection().AddRateLimiting(LoadShippedSettings()).BuildServiceProvider();
        var middleware = CreateIsolatedLimiter(
            provider.GetRequiredService<IOptions<RateLimitingOptions>>().Value,
            provider.GetRequiredService<IOptions<RateLimitThrottleOptions>>().Value);

        var statuses = await PageLayerAsync(middleware, "/ogc/collections/parcels/items");

        statuses.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
    }

    [UnitTest]
    public void ShippedSettings_LeaveGeneralLimitingOffAndThrottlesOn()
    {
        using var provider = new ServiceCollection().AddRateLimiting(LoadShippedSettings()).BuildServiceProvider();

        provider.GetRequiredService<IOptions<RateLimitingOptions>>().Value.Enabled.Should().BeFalse();
        provider.GetRequiredService<IOptions<RateLimitThrottleOptions>>().Value.Enabled.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("/ogc/collections/parcels/items")]
    [InlineData("/rest/services/city/FeatureServer/0/query")]
    [InlineData("/rest/services/city/FeatureServer/0")]
    public async Task OptedInDefaults_DesktopGisPagingOneLayer_IsNeverRefused(string path)
    {
        var middleware = CreateIsolatedLimiter(new RateLimitingOptions { Enabled = true }, new RateLimitThrottleOptions());

        var statuses = await PageLayerAsync(middleware, path);

        statuses.Should().AllBeEquivalentTo(StatusCodes.Status200OK);
    }

    private static IConfiguration LoadShippedSettings()
        => new ConfigurationBuilder()
            .SetBasePath(RepositoryPaths.Resolve("src", "Honua.Server"))
            .AddJsonFile("appsettings.json")
            .AddJsonFile("appsettings.Security.json")
            .Build();

    private static Task<List<int>> PageLayerAsync(RateLimitingMiddleware middleware, string path)
        => InvokeRepeatedlyAsync(middleware, DesktopPagingQueriesPerMinute, () =>
        {
            var context = CreateContext("198.51.100.180");
            context.Request.Path = path;
            return context;
        });
}
