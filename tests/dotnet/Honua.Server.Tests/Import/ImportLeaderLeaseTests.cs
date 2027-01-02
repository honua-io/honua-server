// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Migration;
using Honua.Server.Startup;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Server.Tests.Import;

public sealed class ImportLeaderLeaseUnitTests
{
    [UnitTest]
    public async Task TryAcquireLeadershipAsync_InProductionWithoutALeaseStore_NeverLeads()
    {
        await using var provider = BuildImportServices(Environments.Production);
        var manager = provider.GetRequiredService<GeoservicesImportJobManager>();

        (await manager.LeaderElection.TryAcquireLeadershipAsync()).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("Development")]
    [InlineData("Test")]
    public async Task TryAcquireLeadershipAsync_InLocalEnvironmentWithoutALeaseStore_LeadsItsOwnNode(string environmentName)
    {
        await using var provider = BuildImportServices(environmentName);
        var manager = provider.GetRequiredService<GeoservicesImportJobManager>();

        (await manager.LeaderElection.TryAcquireLeadershipAsync()).Should().BeTrue();
    }

    private static ServiceProvider BuildImportServices(string environmentName)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment
        {
            EnvironmentName = environmentName,
            ApplicationName = "Honua.Server",
            ContentRootPath = AppContext.BaseDirectory,
        });
        services.AddHonuaImportExportAndTileOperations(configuration);
        return services.BuildServiceProvider();
    }
}

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class ImportLeaderLeaseTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task TryAcquireLeadershipAsync_TwoGeoservicesNodesOverOnePostgresLeaseStore_ExactlyOneLeads()
    {
        await using var harness = await CreateHarnessAsync();
        var nodes = new[] { GeoservicesNode(harness), GeoservicesNode(harness) };

        var outcomes = await Task.WhenAll(nodes.Select(node => node.TryAcquireLeadershipAsync()));

        outcomes.Count(leads => leads).Should().Be(1);
        nodes.Count(node => node.IsLeader).Should().Be(1);
    }

    [IntegrationTest]
    public async Task TryAcquireLeadershipAsync_AfterTheLeaderStopsRenewing_TheOtherNodeLeads()
    {
        await using var harness = await CreateHarnessAsync();
        var stopped = GeoservicesNode(harness);
        var successor = GeoservicesNode(harness);
        (await stopped.TryAcquireLeadershipAsync()).Should().BeTrue();
        (await successor.TryAcquireLeadershipAsync()).Should().BeFalse();

        await ExpireAsync(harness, "geoservices:import:leader");

        (await successor.TryAcquireLeadershipAsync()).Should().BeTrue();
        (await stopped.HeartbeatAsync()).Should().BeFalse();
    }

    [IntegrationTest]
    public async Task TryAcquireLeadershipAsync_AfterTheLeaderReleases_TheOtherNodeLeads()
    {
        await using var harness = await CreateHarnessAsync();
        var leader = GeoservicesNode(harness);
        var successor = GeoservicesNode(harness);
        (await leader.TryAcquireLeadershipAsync()).Should().BeTrue();
        (await successor.TryAcquireLeadershipAsync()).Should().BeFalse();

        await leader.ReleaseLeadershipAsync();

        (await successor.TryAcquireLeadershipAsync()).Should().BeTrue();
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(ImportLeaderLeaseTests));

    private static IDistributedLeaderElection GeoservicesNode(ControlPlaneStateHarness harness)
        => new GeoservicesImportJobManager(
            new UniversalProgressStore(),
            NullLogger<GeoservicesImportJobManager>.Instance,
            leaderElection: new LeaseLeaderElection(harness.Leases, "geoservices:import:leader", LeaseLeaderElection.DefaultLeaseDuration))
            .LeaderElection;

    private static Task ExpireAsync(ControlPlaneStateHarness harness, string leaseKey)
        => harness.ExecuteAsync(
            $"UPDATE {harness.Table("leases")} SET expires_at = now() - interval '1 second' WHERE lease_key = @lease_key",
            new NpgsqlParameter("lease_key", leaseKey));
}
