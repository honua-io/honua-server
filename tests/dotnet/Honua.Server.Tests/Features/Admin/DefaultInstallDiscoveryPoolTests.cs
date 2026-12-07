// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Db.Postgres;
using Honua.Db.Postgres.Features.Admin;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.Admin;

// Browsing the server's own database leases from the serving pool, so it must finish even when
// that pool has room for only a few connections at a time.
[Collection("Database.CoreFeatureStore")]
[Protocol(TestProtocols.Admin)]
public sealed class DefaultInstallDiscoveryPoolTests : IAsyncLifetime
{
    private DefaultInstallDatabase _database = null!;
    private string _configured = null!;

    public async Task InitializeAsync()
    {
        _database = await DefaultInstallDatabase.CreateAsync(nameof(DefaultInstallDiscoveryPoolTests));
        _configured = new NpgsqlConnectionStringBuilder(_database.ConnectionString).ConnectionString;
        await _database.ExecuteAsync("CREATE TABLE public.parcels (id integer PRIMARY KEY, geom geometry(Point, 4326))");
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.TableDiscovery)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task DiscoverPostGisTablesAsync_SingleConnectionServingPool_Completes()
    {
        await using var services = CreateServices(maxPoolSize: 1);

        var listed = await BrowseAsync(services);

        listed.Should().Contain("public.parcels").And.NotContain("honua.features").And.NotContain("public.features");
    }

    [IntegrationTest]
    [Operation(Operations.TableDiscovery)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task DiscoverPostGisTableAsync_SingleConnectionServingPool_Completes()
    {
        await using var services = CreateServices(maxPoolSize: 1);
        await using var scope = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var discovery = (PostgreSqlTableDiscoveryService)scope.ServiceProvider.GetRequiredService<ITableDiscoveryService>();

        var table = await discovery.DiscoverPostGisTableAsync(_configured, "public", "parcels", timeout.Token);

        table.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.TableDiscovery)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task DiscoverPostGisTablesAsync_ConcurrentBrowsesOnSmallServingPool_AllComplete()
    {
        await using var services = CreateServices(maxPoolSize: 2);

        var browses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => BrowseAsync(services)));

        browses.Should().AllSatisfy(listed => listed.Should().Contain("public.parcels"));
    }

    private async Task<List<string>> BrowseAsync(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tables = await scope.ServiceProvider.GetRequiredService<ITableDiscoveryService>()
            .DiscoverPostGisTablesAsync(_configured, timeout.Token);
        return tables.Select(table => $"{table.Schema}.{table.Table}").ToList();
    }

    private ServiceProvider CreateServices(int maxPoolSize)
    {
        var pooled = new NpgsqlConnectionStringBuilder(_configured) { MaxPoolSize = maxPoolSize };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = _configured,
            ["Security:ConnectionEncryption:MasterKey"] = "discovery-pool-test-master-key-0123456789"
        }).Build();
        var services = new ServiceCollection().AddLogging()
            .AddSingleton(_ => NpgsqlDataSource.Create(pooled.ConnectionString))
            .AddSingleton<IConfiguration>(configuration);
        services.AddPostgreSqlServices(configuration, ServerCoreSchemaMigrations.Manifest);
        return services.BuildServiceProvider();
    }
}
