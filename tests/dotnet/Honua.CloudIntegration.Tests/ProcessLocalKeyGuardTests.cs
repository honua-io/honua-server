// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Server.Startup;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Honua.CloudIntegration.Tests;

[Trait(CloudIntegrationTraits.Category, CloudIntegrationTraits.LocalSubstrate)]
public sealed class ProcessLocalKeyGuardTests(LocalSubstratePostgresFixture postgres)
    : IClassFixture<LocalSubstratePostgresFixture>
{
    private static readonly byte[] _dataProtectionMagicHeader = [0x09, 0xf0, 0xc9, 0xf0];

    [SkippableFact]
    public async Task Startup_EmptyDatabase_IsAccepted()
    {
        Skip.IfNot(postgres.Available, "A PostGIS Testcontainer is required.");

        await using var services = CreateServices(await postgres.CreateMigratedServerDatabaseAsync());

        var check = () => ManagedSecretStartup.RefuseProcessLocalKeysOverProtectedRecordsAsync(services, CancellationToken.None);

        await check.Should().NotThrowAsync();
    }

    [SkippableFact]
    public async Task Startup_SavedConnectionFromEarlierKeys_IsRefusedNamingTheKeySetting()
    {
        Skip.IfNot(postgres.Available, "A PostGIS Testcontainer is required.");

        var database = await postgres.CreateMigratedServerDatabaseAsync();
        await ExecuteAsync(database, """
            INSERT INTO honua.data_connections (name, host, database_name, username, connection_string_encrypted)
            VALUES ('earlier-keys', 'db.example.test', 'gis', 'reader', '\x0102030405'::bytea)
            """);
        await using var services = CreateServices(database);

        await AssertRefusedAsync(services);
    }

    [SkippableFact]
    public async Task Startup_ProtectedConfigurationDocumentFromEarlierRing_IsRefused()
    {
        Skip.IfNot(postgres.Available, "A PostGIS Testcontainer is required.");

        var database = await postgres.CreateMigratedServerDatabaseAsync();
        byte[] payload = [.. _dataProtectionMagicHeader, .. Guid.NewGuid().ToByteArray(), 0x2a, 0x2a];
        await using (var dataSource = NpgsqlDataSource.Create(database))
        await using (var insert = dataSource.CreateCommand(
            "INSERT INTO honua.configuration_documents (kind, key, payload) VALUES ('oidc-provider', 'corporate', @payload)"))
        {
            insert.Parameters.AddWithValue("payload", payload);
            await insert.ExecuteNonQueryAsync();
        }

        await using var services = CreateServices(database);

        await AssertRefusedAsync(services);
    }

    private static async Task AssertRefusedAsync(IServiceProvider services)
    {
        var check = () => ManagedSecretStartup.RefuseProcessLocalKeysOverProtectedRecordsAsync(services, CancellationToken.None);

        var refusal = await check.Should().ThrowAsync<InvalidOperationException>();
        refusal.Which.Message.Should().Be(ManagedSecretStartup.ProcessLocalKeysRefusal)
            .And.Contain("Operations:SecretChannel:KeyRingProvider");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static ServiceProvider CreateServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton(sp => new JobStoreDatabase(sp.GetRequiredService<NpgsqlDataSource>()));
        return services.BuildServiceProvider();
    }
}
