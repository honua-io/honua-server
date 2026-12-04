// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Honua.Db.Postgres.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ServiceCollectionExtensionsImportRecoveryTests
{
    [Fact]
    public async Task HostWithoutImportProgressTracking_StartsAndStopsTheImportRecovery()
    {
        var services = PostgresServices();
        await using var provider = services.BuildServiceProvider();

        var recovery = ImportRecovery(services, provider);

        await recovery.StartAsync(CancellationToken.None);
        await recovery.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task HostWithImportProgressTracking_ComposesTheImportJobServiceAndItsRecovery()
    {
        var services = PostgresServices();
        services.AddSingleton(Substitute.For<IUniversalProgressStore>());
        services.AddSingleton(Substitute.For<IPerformanceMonitor>());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IImportJobService>().Should().NotBeNull();
        var recovery = ImportRecovery(services, provider);
        await recovery.StartAsync(CancellationToken.None);
        await recovery.StopAsync(CancellationToken.None);
    }

    private static ServiceCollection PostgresServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua_test;Username=honua;Password=test"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);
        return services;
    }

    private static IHostedService ImportRecovery(ServiceCollection services, IServiceProvider provider)
    {
        var descriptor = services.Single(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType?.Name == "InProcessImportJobRecoveryService");
        return (IHostedService)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!);
    }
}
