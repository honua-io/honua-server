// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

internal static class RegisteredPostgresFeatureStore
{
    public static Task<T> RunAsync<T>(
        IReadOnlyDictionary<string, string?> settings,
        IAdoNetDatabaseConnectionProvider connectionProvider,
        Func<IBindableFeatureDataProvider, Task<T>> action)
        => RunWithServicesAsync(settings, services => services.AddSingleton(connectionProvider), action);

    public static async Task<T> RunWithServicesAsync<T>(
        IReadOnlyDictionary<string, string?> settings,
        Action<IServiceCollection> configure,
        Func<IBindableFeatureDataProvider, Task<T>> action)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        Honua.Db.Postgres.ServiceCollectionExtensions.AddPostgreSqlServices(
            services, configuration, TestCoreSchemaMigrations.Manifest);
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(new MetadataV2Graph()));
        services.AddSingleton(Substitute.For<IConnectionEncryptionService>());
        services.AddSingleton(Substitute.For<ISecureConnectionResolver>());
        services.AddSingleton(Substitute.For<IConnectionSecretResolver>());
        configure(services);
        await using var container = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = container.CreateAsyncScope();
        var store = (IBindableFeatureDataProvider)scope.ServiceProvider.GetRequiredService<IFeatureDataProvider>();
        return await action(store);
    }
}
