// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.MultiTenancy;

[Collection("Database")]
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresTenantUsageMeterTests(DatabaseFixtureAdapter database) : IAsyncLifetime
{
    private readonly string _schema = "tenant_usage_" + Guid.NewGuid().ToString("N");

    public async Task InitializeAsync()
    {
        await database.CreateSchemaUnderLockAsync(_schema);
        await using var stream = typeof(PostgresTenantUsageMeter).Assembly.GetManifestResourceStream(
            "Honua.Server.Migrations.209_CreateTenantUsageCounts.sql")
            ?? throw new InvalidOperationException("Tenant usage migration is missing.");
        using var reader = new StreamReader(stream);
        await database.ExecuteDdlUnderLockAsync((await reader.ReadToEndAsync())
            .Replace("$HonuaSchema$", new NpgsqlCommandBuilder().QuoteIdentifier(_schema), StringComparison.Ordinal));
    }

    public Task DisposeAsync() => database.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task RecordRequest_RecreatedPool_PreservesCountsAndCaseSensitiveTenantKeys()
    {
        await using (var pool = NpgsqlDataSource.Create(database.ConnectionString))
        {
            var writer = new PostgresTenantUsageMeter(new JobStoreDatabase(pool, _schema), pool);
            writer.RecordRequest("North").Should().Be(1);
            (await writer.RecordRequestAsync("North")).Should().Be(2);
            (await writer.RecordRequestAsync("north")).Should().Be(1);
        }
        var reader = Store();
        reader.Snapshot().Should().Equal(new TenantUsageSnapshot("North", 2), new TenantUsageSnapshot("north", 1));
        (await reader.SnapshotAsync()).Should().Equal(reader.Snapshot());
    }

    [IntegrationTest]
    public async Task RecordRequest_ConcurrentNodes_CountsEveryRequestOnce()
    {
        var first = Store();
        var second = Store();
        var counts = await Task.WhenAll(Enumerable.Range(0, 40).Select(index =>
            (index % 2 == 0 ? first : second).RecordRequestAsync("tenant").AsTask()));
        counts.Order().Should().Equal(Enumerable.Range(1, 40).Select(count => (long)count));
        (await first.SnapshotAsync()).Should().Equal(new TenantUsageSnapshot("tenant", 40));
    }

    [IntegrationTest]
    public async Task RecordRequest_BlankTenant_DoesNotCreateCount()
    {
        var meter = Store();
        meter.RecordRequest(" ").Should().Be(0);
        (await meter.RecordRequestAsync("")).Should().Be(0);
        (await meter.SnapshotAsync()).Should().BeEmpty();
    }

    private PostgresTenantUsageMeter Store() => new(new JobStoreDatabase(database.DataSource, _schema), database.DataSource);
}
