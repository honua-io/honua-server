// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Infrastructure.SharedCaching;

internal static class SharedCacheExtensions
{
    internal static IServiceCollection AddSharedCachePolicy(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SharedCacheOptions>().Bind(configuration.GetSection(SharedCacheOptions.SectionName));
        services.AddSingleton<IConfigurationDocumentationContributor, SharedCacheConfigurationDocumentationContributor>();
        services.TryAddSingleton<ICdnInvalidator, NoCdnInvalidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(static provider =>
            new CatalogRevisionLagTracker(provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(static provider =>
            new SharedCacheObservabilityTracker(provider.GetRequiredService<TimeProvider>()));
        AddPostPurgeTileWarming(services);
        AddCdnPurgeCoordination(services);
        services.TryAddSingleton<CdnInvalidationService>();
        services.AddHostedService<CdnPendingPurgeFlush>();
        return services;
    }

    private static void AddPostPurgeTileWarming(IServiceCollection services)
    {
        services.TryAddSingleton(static provider => new HotTileTracker(
            provider.GetService<IOptionsMonitor<SharedCacheOptions>>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddHttpClient(HttpTileCacheWarmRequester.HttpClientName, static client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Honua-Cache-Warmer/1.0");
                client.DefaultRequestHeaders.TryAddWithoutValidation(
                    HeaderNames.AcceptEncoding,
                    HttpTileCacheWarmRequester.DefaultAcceptEncoding);
            })
            .ConfigurePrimaryHttpMessageHandler(static () => PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                new PinnedDnsHandlerOptions
                {
                    Messages = new PinnedDnsFailureMessages(
                        "Cache warming target resolves to a disallowed network address.",
                        "Cache warming request failed to connect to the target host."),
                }));
        services.TryAddSingleton<ITileCacheWarmRequester, HttpTileCacheWarmRequester>();
        services.TryAddSingleton(static provider => new PostPurgeTileWarmingService(
            provider.GetRequiredService<HotTileTracker>(),
            provider.GetRequiredService<ITileCacheWarmRequester>(),
            new PostPurgeTileWarmingDependencies
            {
                Options = provider.GetService<IOptionsMonitor<SharedCacheOptions>>(),
                TimeProvider = provider.GetRequiredService<TimeProvider>(),
                Logger = provider.GetService<ILogger<PostPurgeTileWarmingService>>(),
                ApplicationStopping = provider.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None,
            }));
    }

    private static void AddCdnPurgeCoordination(IServiceCollection services)
    {
        services.TryAddSingleton(static provider =>
        {
            var shared = new CdnPurgeCoordination
            {
                TimeProvider = provider.GetRequiredService<TimeProvider>(),
                HttpContextAccessor = provider.GetService<IHttpContextAccessor>(),
                Options = provider.GetService<IOptionsMonitor<SharedCacheOptions>>(),
                LeaseStore = provider.GetService<ILeaseStore>(),
                Budget = provider.GetService<ICdnPurgeBudget>(),
                Observability = provider.GetRequiredService<SharedCacheObservabilityTracker>(),
                TileWarmer = provider.GetRequiredService<PostPurgeTileWarmingService>(),
                ApplicationStopping = provider.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None,
            };
            var reliability = new CdnPurgeReliability(
                provider.GetRequiredService<ICdnInvalidator>(),
                provider.GetRequiredService<ILogger<CdnPurgeReliability>>(),
                shared);
            return shared with { Reliability = reliability };
        });
        services.TryAddSingleton(static provider => provider.GetRequiredService<CdnPurgeCoordination>().Reliability!);
    }

    internal static TBuilder WithSharedCacheClass<TBuilder>(this TBuilder builder, ResponseCacheClass cacheClass)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new SharedCacheClassMetadata(cacheClass));
        builder.WithETag();
        builder.AddEndpointFilter(static async (invocation, next) =>
        {
            var result = await next(invocation).ConfigureAwait(false);
            result = await SharedResponseETag.ApplyAsync(invocation.HttpContext, result).ConfigureAwait(false);
            SharedCacheResponse.Apply(invocation.HttpContext);
            return result;
        });
        return builder;
    }
}
