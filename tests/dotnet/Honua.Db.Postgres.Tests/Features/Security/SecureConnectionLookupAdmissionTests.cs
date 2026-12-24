// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Security;

[Collection("Database")]
[Protocol(ProtocolNames.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class SecureConnectionLookupAdmissionTests(PostgresFixture fixture)
{
    private const string NamedConnection = "lookups";

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData(NamedConnection)]
    public async Task OpenLookupConnectionAsync_LetsOnlyTheNextStepPassAnEarlierArrival(string? connectionName)
    {
        using var gate = new QueryConcurrencyGate(new ConnectionLimits { MaxConcurrentQueries = 1 });
        using var primary = new CachingDatabaseConnectionProvider(
            fixture.DataSource, NullLogger<CachingDatabaseConnectionProvider>.Instance, concurrencyGate: gate);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:SecureConnection:Name"] = connectionName })
            .Build();
        using var dataSources = new SecureConnectionDataSourceCache(configuration);
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(NamedConnection, Arg.Any<CancellationToken>()).Returns(fixture.ConnectionString);
        using var provider = new SecureConnectionAwareDatabaseProvider(
            primary, resolver, dataSources, configuration,
            NullLogger<SecureConnectionAwareDatabaseProvider>.Instance, concurrencyGate: gate);

        var lookup = await provider.OpenLookupConnectionAsync();
        var arrival = gate.WaitAsync(CancellationToken.None);
        var read = provider.OpenConnectionAsync();
        await WaitForQueueAsync(gate, 2);
        await lookup.DisposeAsync();

        await using (await read)
        {
            Assert.False(arrival.IsCompleted);
            Assert.Equal(0, gate.AvailableSlots);
        }

        Assert.True(await arrival);
        gate.Release();
        Assert.Equal(1, gate.AvailableSlots);
    }

    private static async Task WaitForQueueAsync(QueryConcurrencyGate gate, int waiters)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (gate.GetPressure().QueuedWaiters < waiters)
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
