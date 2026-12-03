// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Migration.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Protocols.Ogc.Api.Processes;

internal static class OgcProcessesServiceCollectionExtensions
{
    public static IServiceCollection AddOgcProcesses(
        this IServiceCollection services,
        IConfiguration configuration,
        string? hostEnvironmentName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<OgcProcessesOptions>(
            configuration.GetSection(OgcProcessesOptions.SectionName));
        services.AddHttpClient(OgcProcessInputReferenceHttpClient.Name, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(
                static () => PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(OgcApiFeaturesMigrationScanner.PinnedDnsOptions));

        var citeEchoEnabled = OgcProcessesCiteEchoFixture.IsEnabled(
            configuration,
            hostEnvironmentName);
        services.Replace(
            ServiceDescriptor.Singleton<IOgcProcessesCatalog>(serviceProvider =>
                new OgcProcessesCiteEchoCatalog(
                    serviceProvider.GetRequiredService<IProcessCatalog>(),
                    citeEchoEnabled)));

        if (citeEchoEnabled)
        {
            RegisterCiteEchoFixture(services);
        }

        return services;
    }

    private static void RegisterCiteEchoFixture(IServiceCollection services)
    {
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IProcessExecutor, OgcProcessesCiteEchoExecutor>());
    }
}
