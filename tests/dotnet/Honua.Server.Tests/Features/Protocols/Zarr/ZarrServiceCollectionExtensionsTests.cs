// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Protocol(TestProtocols.TestQuality)]
public sealed class ZarrServiceCollectionExtensionsTests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public void AddZarrServices_WithScopedMetadata_ValidatesAndIsolatesTileServices()
    {
        var services = CreateServices();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var firstService = first.ServiceProvider.GetRequiredService<IZarrTileService>();

        first.ServiceProvider.GetRequiredService<IZarrTileService>().Should().BeSameAs(firstService);
        second.ServiceProvider.GetRequiredService<IZarrTileService>().Should().NotBeSameAs(firstService);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task AddZarrServices_AfterRequestScopeEnds_PreservesCatalogRegistrations()
    {
        using var provider = CreateServices().BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        ZarrRegistration registration;
        using (var first = provider.CreateScope())
        {
            registration = await first.ServiceProvider.GetRequiredService<IZarrStore>()
                .RegisterAsync(new ZarrRegistrationRequest
                {
                    LayerId = 1,
                    Name = "Request scope regression",
                    Provider = CloudStorageProvider.Local,
                    Bucket = "test",
                    RootPath = "coverage.zarr"
                });
        }

        using var second = provider.CreateScope();
        var store = second.ServiceProvider.GetRequiredService<IZarrStore>();
        (await store.GetAsync(registration.Id)).Should().BeEquivalentTo(registration);
        (await store.ListByLayerAsync(registration.LayerId)).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(registration);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AddZarrServices_WithScopedMetadataAndAuthorization_ResolvesWithinEachRequestScope()
    {
        var services = CreateServices();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();

        var firstService = firstScope.ServiceProvider.GetRequiredService<IZarrTileService>();
        firstService.Should().BeSameAs(firstScope.ServiceProvider.GetRequiredService<IZarrTileService>());
        firstService.Should().NotBeSameAs(secondScope.ServiceProvider.GetRequiredService<IZarrTileService>());

        Action resolveFromRoot = () => provider.GetRequiredService<IZarrTileService>();
        resolveFromRoot.Should().Throw<InvalidOperationException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AddZarrServices_WithPreRegisteredStore_PreservesExistingImplementation()
    {
        var services = new ServiceCollection();
        var existing = Substitute.For<IZarrStore>();
        services.AddLogging();
        services.AddScoped(_ => Substitute.For<IMetadataV2GraphProvider>());
        services.AddScoped(_ => Substitute.For<ILayerAccessAuthorizer>());
        services.AddSingleton(Substitute.For<ITileMatrixSetRegistry>());
        services.AddSingleton<IZarrStore>(existing);
        ZarrServiceCollectionExtensions.AddZarrServices(services);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        provider.GetRequiredService<IZarrStore>().Should().BeSameAs(existing);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AddZarrServices_WithoutDatabaseStore_LogsInMemoryFallback()
    {
        var messages = new List<string>();
        var services = CreateServices();
        services.AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(messages));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        provider.GetRequiredService<IZarrStore>().Should().BeOfType<InMemoryZarrStore>();
        messages.Should().Contain(message => message.Contains(nameof(InMemoryZarrStore), StringComparison.Ordinal));
    }

    private sealed class CapturingLoggerProvider(List<string> messages) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(messages);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => messages.Add(formatter(state, exception));
    }

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => Substitute.For<IMetadataV2GraphProvider>());
        services.AddScoped(_ => Substitute.For<ILayerAccessAuthorizer>());
        services.AddSingleton(Substitute.For<ITileMatrixSetRegistry>());
        ZarrServiceCollectionExtensions.AddZarrServices(services);
        return services;
    }
}
