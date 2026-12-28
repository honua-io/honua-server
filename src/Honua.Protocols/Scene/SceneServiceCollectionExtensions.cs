// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Catalog;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Protocols.Scene;

internal static class SceneServiceCollectionExtensions
{
    public static IServiceCollection AddScene(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<SceneDatasetOptions>(configuration.GetSection(SceneDatasetOptions.SectionName));
        services.Configure<SceneObjectOriginOptions>(configuration.GetSection(SceneObjectOriginOptions.SectionName));
        services.TryAddSingleton<ISceneDatasetRegistry, ConfigurationSceneDatasetRegistry>();
        services.TryAddSingleton<ISceneObjectOriginReader, SceneObjectOriginReader>();
        services.TryAddScoped<ISceneCatalogReader, SceneCatalogReader>();

        // Bind scene access signing options without ValidateOnStart() and
        // without ValidateDataAnnotations(): deployments that serve only
        // public scenes (no AccessPolicy on any registered scene) must be
        // able to start without a SigningKey configured, and data-annotation
        // validation throws OptionsValidationException, which is not a
        // subclass of InvalidOperationException and would silently bypass
        // the SceneAccessEnvelopeService constructor's structured fail-closed
        // path. The constructor enforces all bounds (signing-key presence,
        // TTL range, refresh fraction range) as InvalidOperationException
        // throws, which the scene endpoints catch at the resolve site to
        // surface a structured 500 + OptionsMisconfigured (8415) log so a
        // misconfigured protected-scene deployment is operationally visible
        // without taking the rest of the server down.
        services.AddOptions<SceneAccessSigningOptions>()
            .Bind(configuration.GetSection(SceneAccessSigningOptions.SectionName));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<II3sSceneResourceProvider, HostedI3sSceneResourceProvider>();
        services.TryAddSingleton<SceneAccessEnvelopeService>();
        services.Configure<OutputCacheOptions>(static options =>
            options.AddBasePolicy(
                static policy => policy.AddPolicy<SceneOutputCacheMetricsPolicy>(),
                excludeDefaultPolicy: true));

        return services;
    }
}
