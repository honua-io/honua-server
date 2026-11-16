// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.MultiTenancy.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.MultiTenancy;

[Collection("Database")]
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresTenantCatalogTests(DatabaseFixtureAdapter database) : IAsyncLifetime
{
    private readonly string _schema = "tenant_catalog_" + Guid.NewGuid().ToString("N");

    public async Task InitializeAsync()
    {
        await database.CreateSchemaUnderLockAsync(_schema);
        await using var stream = typeof(PostgresTenantCatalog).Assembly.GetManifestResourceStream(
            "Honua.Server.Migrations.188_CreateTenantCatalog.sql")
            ?? throw new InvalidOperationException("Tenant catalogue migration is missing.");
        using var reader = new StreamReader(stream);
        await database.ExecuteDdlUnderLockAsync((await reader.ReadToEndAsync())
            .Replace("$HonuaSchema$", _schema, StringComparison.Ordinal));
    }

    public Task DisposeAsync() => database.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task AddAsync_RecreatedPoolAndMixedCaseLookup_PreserveEveryField()
    {
        var tenant = Tenant("North");
        await using (var pool = NpgsqlDataSource.Create(database.ConnectionString))
        {
            var writer = new PostgresTenantCatalog(new JobStoreDatabase(pool, _schema));
            (await writer.TryAddAsync(tenant)).Should().BeTrue();
        }
        var reader = Store();
        (await reader.GetAsync("NORTH")).Should().BeEquivalentTo(tenant);
        (await reader.TryAddAsync(tenant with { TenantId = "north", DisplayName = "replacement" })).Should().BeFalse();
        (await reader.GetAsync("north")).Should().BeEquivalentTo(tenant);
    }

    [IntegrationTest]
    public async Task AddAsync_ConcurrentNodes_OnlyOneCreatesTenant()
    {
        var first = Store();
        var second = Store();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
            (index % 2 == 0 ? first : second).TryAddAsync(Tenant(index % 2 == 0 ? "North" : "NORTH"))));
        results.Count(created => created).Should().Be(1);
        (await second.ListAsync()).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task UpdateAsync_MissingAndExistingTenant_PreservesContractAndOrdering()
    {
        var writer = Store();
        var reader = Store();
        (await writer.UpdateAsync(Tenant("missing"))).Should().BeNull();
        await writer.TryAddAsync(Tenant("Zulu"));
        await writer.TryAddAsync(Tenant("alpha"));
        var updated = Tenant("ALPHA") with { Status = TenantStatus.Suspended, Plan = "updated" };
        (await writer.UpdateAsync(updated)).Should().BeEquivalentTo(updated);
        (await reader.GetAsync("alpha")).Should().BeEquivalentTo(updated);
        (await reader.ListAsync()).Select(item => item.TenantId).Should().Equal("ALPHA", "Zulu");
    }

    [IntegrationTest]
    public async Task UnicodeIdentity_MatchesInMemoryCatalogForCreateLookupAndUpdate()
    {
        var shared = Store();
        var local = new InMemoryTenantCatalog();
        string[] ids = ["s", "ſ", "i", "ı", "k", "K", "μ", "µ", "𐐀", "𐐨"];
        foreach (var id in ids)
        {
            (await shared.TryAddAsync(Tenant(id))).Should().Be(await local.TryAddAsync(Tenant(id)), id);
        }
        foreach (var id in ids)
        {
            (await shared.GetAsync(id)).Should().BeEquivalentTo(await local.GetAsync(id), id);
            var update = Tenant(id) with { DisplayName = "updated " + id };
            (await shared.UpdateAsync(update)).Should().BeEquivalentTo(await local.UpdateAsync(update), id);
            (await shared.GetAsync(id)).Should().BeEquivalentTo(await local.GetAsync(id), id);
        }
        (await shared.ListAsync()).Should().BeEquivalentTo(await local.ListAsync());
    }

    private PostgresTenantCatalog Store() => new(new JobStoreDatabase(database.DataSource, _schema));

    private static TenantRecord Tenant(string id) => new()
    {
        TenantId = id,
        DisplayName = "Tenant \"quoted\"",
        Status = TenantStatus.Active,
        PriorStatus = TenantStatus.Suspended,
        Plan = "sample",
        CreatedAt = DateTimeOffset.Parse("2026-11-14T01:02:03.1234567+02:00", CultureInfo.InvariantCulture),
        UpdatedAt = DateTimeOffset.Parse("2026-11-14T02:03:04.7654321+02:00", CultureInfo.InvariantCulture),
        SuspendedAt = DateTimeOffset.Parse("2026-11-14T03:04:05+02:00", CultureInfo.InvariantCulture),
        DeletedAt = DateTimeOffset.Parse("2026-11-14T04:05:06+02:00", CultureInfo.InvariantCulture),
    };
}
